using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Connections;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using CouchCoop.MirrorProtocol.Envelopes;

namespace CouchCoop.Mod.Session;

/// <summary>
/// Abstraction over a spawned headless game process. Exists so the slot-allocation / dedup / reuse /
/// release bookkeeping in <see cref="HeadlessClientManager"/> can be unit-tested with fakes instead of
/// spawning real game processes. <see cref="HeadlessClientManager.TryCreate"/> uses the real
/// <see cref="OsHeadlessProcess"/> implementation.
/// </summary>
public interface IHeadlessProcess
{
    int Id { get; }
    bool HasExited { get; }
    int ExitCode { get; }

    /// <summary>
    /// Ask the process to shut down cleanly (Linux: SIGTERM). This lets the headless run its normal
    /// teardown — crucially an ENet disconnect/leave — so the host's netcode drops the peer and no
    /// phantom lobby player is left behind. Returns true if the signal was delivered.
    /// </summary>
    bool RequestGracefulStop();

    /// <summary>Forcibly terminate the process and its children (Linux: SIGKILL). Used as a fallback.</summary>
    void Kill();

    void Dispose();
}

internal interface IHeadlessProcessExitSignal
{
    Task WaitForExitAsync(CancellationToken cancellationToken);
    void KillForHostExit() => ((IHeadlessProcess)this).Kill();
}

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

    // How long to wait for a SIGTERM'd headless to exit on its own (ENet leave + teardown) before
    // escalating to SIGKILL. Generous enough to let an ENet disconnect packet flush to the host,
    // short enough that slot reuse on reconnect isn't noticeably delayed.
    internal static readonly TimeSpan GracefulStopTimeout = TimeSpan.FromSeconds(3);

    internal static readonly TimeSpan DefaultSeatShutdownGrace = HeadlessDisconnectExitSequence.ForceExitDelay + TimeSpan.FromSeconds(2.5);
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
    /// Which seat ports are already owned by something else on this computer, measured BEFORE <c>_lock</c> is
    /// taken and handed to the locked allocation as a plain lookup.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The pre-lock timing is the same rule <see cref="MaxSlot"/> documents, for a different reason: this probe
    /// does not marshal to the game's main thread, but it CAN block for
    /// <see cref="SeatPortAvailability.ProbeTimeout"/> per port when a local firewall rule drops the packet
    /// instead of refusing it — and the main thread takes <c>_lock</c> on every screen change. Probes run
    /// concurrently so a pathological port costs one timeout for the whole survey, not one each.
    /// </para>
    /// <para>
    /// A slot already running one of OUR seats surveys as occupied (its own listener answers). That is harmless:
    /// every branch that could act on the result returns earlier for a live process.
    /// </para>
    /// </remarks>
    private async Task<Dictionary<int, string>> SurveySeatPortsAsync(
        int maxSlot,
        string? displayName,
        ulong? targetNetId,
        CancellationToken cancellationToken)
    {
        var slots = new List<int>();
        void Consider(int slot)
        {
            if (slot >= MinSlot && slot <= maxSlot && !slots.Contains(slot)) slots.Add(slot);
        }

        if (targetNetId is ulong netId && TryNetIdToSlot(netId, maxSlot, out var boundSlot)) Consider(boundSlot);
        if (NormalizeName(displayName) is { } name)
        {
            lock (_lock)
            {
                if (_nameToSlot.TryGetValue(name, out var claimed)) Consider(claimed);
            }
        }

        for (var slot = MinSlot; slot <= maxSlot && slots.Count < MaxSurveyedSeatPorts; slot++) Consider(slot);

        var probed = await Task.WhenAll(slots.Select(async slot =>
            (Slot: slot, Owner: await _seatPortProbe(SlotToPort(slot), cancellationToken).ConfigureAwait(false))))
            .ConfigureAwait(false);

        var occupied = new Dictionary<int, string>();
        foreach (var (slot, owner) in probed)
        {
            if (!string.IsNullOrWhiteSpace(owner)) occupied[slot] = owner;
        }

        return occupied;
    }


    /// <summary>
    /// The highest slot currently allocatable: <see cref="MinSlot"/> plus however many seats the live lobby has
    /// room for, clamped to <see cref="SlotCeiling"/>.
    /// <para>
    /// Read FRESH on every use rather than cached at construction, deliberately. The two multiplayer limit mods
    /// raise the lobby cap at different moments — "Unlimited" rewrites the argument the lobby is built with (right
    /// from the start), while "Multiplayer Limit Break" writes the field from its own join/connect hooks (so an
    /// early read still sees the stock 4) — and the host mod is constructed long before either has run. A cached
    /// cap would pin us to whatever happened to be true at startup.
    /// </para>
    /// <para>
    /// NEVER evaluate this while holding <c>_lock</c>. The probe (CouchCoopLobbyParticipation.MaxCouchSeats) is a
    /// lobby-cap read that BLOCKS on a marshal to the game's main thread, and the main thread itself takes <c>_lock</c>
    /// (<see cref="DescribeSeats()"/> via the screen-change session resend, <see cref="Dispose"/> at shutdown) — so a
    /// probe under the lock is an ABBA deadlock that freezes the whole game. That was the room-load freeze: a room
    /// change fires the session resend on BOTH the scene-watcher thread and the main thread; the watcher won the
    /// lock, evaluated this inside it, and parked forever on a main thread that was parked on the lock. Public
    /// entry points snapshot this once, before locking, and hand the value to their locked helpers.
    /// </para>
    /// </summary>
    private int MaxSlot
    {
        get
        {
            // UNPROBED (a standalone server, a test) is a different answer from PROBED-AND-UNKNOWN. With no probe
            // nothing here has ever known the lobby and the stock three seats are the historical behaviour. A
            // probe that reports null means there is a host but no lobby to ask RIGHT NOW — mid-run, or on the
            // main menu — and the stock three would then be a cap we invented: the netId-BOUND respawn path is
            // live exactly then, so assuming three is how a mid-run rejoin by seat 1005 of an eight-player game
            // used to be refused as "not a seat". With no cap to apply, the guard band is the only real limit,
            // which is what it is for. Nothing widens the NEW-peer window, which MirrorJoinContext.SpawnAllowed
            // still shuts whenever there is no lobby.
            int? seats = null;
            var probed = false;
            if (_maxSeatsProbe is not null)
            {
                try
                {
                    seats = _maxSeatsProbe();
                    probed = true;
                }
                catch (Exception ex)
                {
                    // A cap we cannot read must never cost anyone their seat: fall back to the stock three.
                    CouchCoopLog.Stderr($"max-seats probe failed ({ex.GetType().Name}: {ex.Message}) — assuming {DefaultSeats}.");
                }
            }

            return SlotForSeats(seats, probed);
        }
    }

    // The top slot for a lobby with room for `seats` couch seats: `probed` says whether anyone asked the lobby at all
    // (see MaxSlot's remarks for why unprobed and probed-and-unknown differ).
    private static int SlotForSeats(int? seats, bool probed)
    {
        var ceiling = SlotCeiling - MinSlot + 1;
        var effective = seats ?? (probed ? ceiling : DefaultSeats);
        return MinSlot - 1 + Math.Clamp(effective, 1, ceiling);
    }

    /// <summary>
    /// <see cref="MaxSlot"/> for a caller that has ALREADY read the live lobby's couch-seat room (with the roster, in
    /// one hop to the main thread) and hands it in, so this asks the game nothing. A manager built with no probe was
    /// never told there is a lobby to ask and keeps the stock three seats whatever it is handed, exactly as
    /// <see cref="MaxSlot"/> does; a manager with a probe treats a null answer as "no lobby to ask right now".
    /// </summary>
    private int MaxSlotFromCap(int? maxCouchSeats)
        => _maxSeatsProbe is null ? SlotForSeats(null, probed: false) : SlotForSeats(maxCouchSeats, probed: true);

    /// <summary>
    /// Whether the host's game is currently INSIDE a run (anything past character select). The one question that
    /// decides whether a seat whose process is gone may be launched again — see the refusal in
    /// <see cref="AllocateHeadless"/>.
    /// <para>
    /// FALSE on the multiplayer load-saved-run lobby, deliberately and load-bearingly: the host is between runs
    /// there (no live run, a save waiting to be resumed), and that lobby is the one screen a departed seat
    /// genuinely CAN rejoin through. Gating on this predicate therefore shuts the mid-run launch without touching
    /// the rejoin flow that works.
    /// </para>
    /// <para>
    /// Do not evaluate this while holding <c>_lock</c>; public entry points snapshot it before locking and hand the
    /// value down. The production probe is one typed member read (no state snapshot, no marshal), so today it could
    /// not deadlock; the discipline stays because the probe is an injected delegate, and one that waited on the
    /// game's main thread — which takes <c>_lock</c> — would bring back the deadlock <see cref="MaxSlot"/> spells out.
    /// </para>
    /// <para>
    /// A missing probe, or one that throws, reads as NO RUN. The gate exists to refuse a launch the host would
    /// reject anyway, so guessing "in a run" from an unreadable state would cost a player their seat on a screen
    /// where nothing was wrong; the game refuses the peer itself if we are wrong the other way.
    /// </para>
    /// </summary>
    private bool RunInProgress
    {
        get
        {
            if (_runInProgressProbe is null) return false;
            try
            {
                return _runInProgressProbe();
            }
            catch (Exception ex)
            {
                CouchCoopLog.Stderr(
                    $"run-in-progress probe failed ({ex.GetType().Name}: {ex.Message}) — assuming no run.");
                return false;
            }
        }
    }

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

    // Trim + case-fold display names so reconnects/dedup are stable regardless of incidental
    // whitespace or capitalization differences from the browser.
    private static string? NormalizeName(string? name)
    {
        var trimmed = name?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    /// <summary>
    /// Ensures a headless instance exists for <paramref name="sessionId"/> and returns its
    /// browser-server port once it responds to HTTP. Returns null if all slots are occupied
    /// or if the headless process fails to become ready within <see cref="DefaultSeatReadyTimeoutSeconds"/>
    /// (overridable — see <see cref="SeatReadyTimeoutEnvironmentVariable"/>).
    /// <para>
    /// A player's <paramref name="displayName"/> CLAIMS a slot (→ a fixed netId) for the host's lifetime. A
    /// same-name return reuses that slot: if its headless is still LIVE it is shared as-is — that shared instance
    /// is the whole mid-run RECONNECT, and it is load-bearing: the browser goes away, the seat's process keeps
    /// playing (see <see cref="MarkDetached"/>), and the returning browser re-attaches to the peer the run still
    /// has. If the process is GONE the claim is remembered but a replacement can only be launched between runs;
    /// see <see cref="RunInProgress"/> and the refusal in <see cref="AllocateHeadless"/>.
    /// </para>
    /// <para>
    /// When <paramref name="allowNewSlot"/> is false, only REUSE of an existing name claim is permitted — a
    /// brand-new name returns null instead of launching, so no NEW mirror client is instanced mid-run. That flag
    /// is about a new PLAYER; whether a claimed-but-dead seat may be re-launched is a separate question, answered
    /// by <see cref="RunInProgress"/> (a launch mid-run is refused on every path).
    /// </para>
    /// <para>
    /// <paramref name="onSlotBound"/> reports <c>(netId, name)</c> the moment this player's slot is bound —
    /// BEFORE the headless process is launched, and therefore ~20-60s before this method returns (readiness).
    /// It exists so the caller can register the display-name override for that netId early enough to beat the
    /// HOST's nameplate: the host writes <c>NRemoteLobbyPlayer</c>'s label ONCE in <c>_Ready()</c> from
    /// <c>PlatformUtil.GetPlayerNameRaw</c>, whose fallback is the durable <c>mp_names.json</c> roster as the host
    /// process parsed it at ITS start — i.e. whoever last held this netId, possibly in an earlier session.
    /// Registering only after readiness (the old behavior) always lost that race, so a NEW joiner's widget kept
    /// the fallback name. The cure is this early override, not erasing the roster (it is deliberately durable —
    /// see <see cref="MultiplayerNamesFile"/>): an override always wins where one exists.
    /// See <see cref="ReportSlotBound"/> for the callback's re-entrancy contract.
    /// </para>
    /// <para>
    /// <paramref name="targetNetId"/> switches slot selection from "by name" to "by SEAT": the slot is
    /// <c>netId - 1000</c> (<see cref="TryNetIdToSlot"/>) instead of whatever <see cref="AllocateSlotForNewNameLocked"/>
    /// happens to pick. This is what makes a rejoin THROUGH THE LOAD-SAVED-RUN LOBBY work at all: that lobby
    /// disconnects any client whose netId is not in the loaded save (<c>NetError.NotInSaveGame</c>), so a headless
    /// spawned on a name-chosen slot almost never carries the seat's netId and is bounced on arrival, no matter
    /// how the picker labelled it. Passing the seat's netId here is the whole cure. It does NOT open a rejoin into
    /// a RUNNING run — nothing does; see <paramref name="runInProgress"/>. Everything else on this method is
    /// unchanged and applies equally: the slot is still name-CLAIMED (so a later same-name return reuses it), a
    /// live instance on that slot is still shared rather than respawned, a detach is still cleared, and
    /// <paramref name="onSlotBound"/> still fires before the launch.
    /// </para>
    /// </summary>
    /// <param name="maxSlot">
    /// The caller's PRE-LOCK snapshot of <see cref="MaxSlot"/>. Taken by the caller, not here, because the same
    /// value is needed to decide which seat ports to survey — and both must be settled before <c>_lock</c>.
    /// </param>
    /// <param name="runInProgress">
    /// The caller's PRE-LOCK snapshot of <see cref="RunInProgress"/> — taken by the caller for the same reason
    /// <paramref name="maxSlot"/> is (see <see cref="RunInProgress"/>).
    /// True refuses every LAUNCH here; it never touches the reuse of a process that is already running.
    /// </param>
    /// <param name="occupiedSeatPorts">
    /// Seat slots whose browser port already has a foreign owner (see <see cref="SurveySeatPortsAsync"/>). A
    /// brand-new player is routed around them; a PINNED seat — a netId-bound rejoin, or a returning name whose
    /// claim is its identity in the host's run — cannot move, so an owner on its port fails the join immediately
    /// with <see cref="SeatReadinessVerdict.PortTakenCode"/> rather than spawning a seat the browser could never
    /// reach.
    /// </param>
    private HeadlessAllocation? AllocateHeadless(
        Guid sessionId,
        string? displayName,
        CancellationToken ct,
        int maxSlot,
        IReadOnlyDictionary<int, string> occupiedSeatPorts,
        bool runInProgress,
        bool allowNewSlot = true,
        Action<ulong, string?>? onSlotBound = null,
        SeatBrowserRouteMode routeMode = SeatBrowserRouteMode.Direct,
        ulong? targetNetId = null)
    {
        var name = NormalizeName(displayName);
        int slot;
        // Set when we respawn on a claimed-but-dead slot (a reconnect): after releasing the lock we force-evict
        // any stale ENet peer still holding this netId so the respawned headless's same-netId handshake isn't
        // rejected (IdCollision). Done off the lock — the eviction marshals to the game thread.
        var evictNetIdAfterSpawn = (ulong?)null;
        lock (_lock)
        {
            if (_disposed || _hostExiting)
            {
                if (_hostExiting) CouchCoopLog.Stderr("headless spawn refused: host is exiting");
                return null;
            }
            ReapDeadSlotsLocked();

            // Already assigned to this session (e.g. caller re-entered). A netId-BOUND request short-circuits only
            // when the session is already on THAT seat — otherwise the viewer picked a different seat on the same
            // connection and must actually be re-bound, not silently handed their previous instance.
            if (_sessionToSlot.TryGetValue(sessionId, out slot)
                && (targetNetId is null || SlotToNetId(slot) == targetNetId.Value))
            {
                CancelBrowserReconnectGraceLocked(slot);
                _detachedSlots.Remove(slot);
                return new(SlotToPort(slot), NewProcess: false);
            }

            // Drop dead PROCESS handles for orphaned/crashed headless (Release never ran). KEEPS each slot's
            // name claim so a same-name reconnect re-spawns on the same slot/netId (see ReapDeadSlotsLocked).
            ReapDeadSlotsLocked();

            // A netId-BOUND request names its slot outright; a plain request resolves one from the display name.
            int? boundSlot = null;
            if (targetNetId is ulong wantedNetId)
            {
                if (!TryNetIdToSlot(wantedNetId, maxSlot, out var seatSlot))
                {
                    // The caller handed us a netId that is not one of our seats (the host itself, a genuine remote
                    // player, a garbled id). Refusing here — rather than clamping into range — keeps us from ever
                    // spawning an instance that impersonates somebody else's peer.
                    CouchCoopLog.Stderr($"headless netId-bound join rejected: netId={wantedNetId} is not a couch-coop seat");
                    return null;
                }

                boundSlot = seatSlot;
            }

            // Same display name → reuse that player's claimed slot (→ same netId). Take over this session.
            var reusingClaim = false;
            if (boundSlot is int seatBoundSlot)
            {
                // ---- netId-BOUND path ------------------------------------------------------------------------
                // The seat, not the name, decides the slot. Everything below mirrors the name-reuse branch (session
                // takeover, detach clear, live-instance sharing, respawn + stale-peer eviction) — only the SELECTION
                // differs. The name claim is then (re)pointed at this slot so a later plain same-name return lands
                // back on the same seat.
                slot = seatBoundSlot;
                foreach (var sk in _sessionToSlot.Where(p => p.Value == slot && p.Key != sessionId).Select(p => p.Key).ToList())
                    _sessionToSlot.Remove(sk);
                _sessionToSlot[sessionId] = slot;
                CancelBrowserReconnectGraceLocked(slot);
                _detachedSlots.Remove(slot);

                // Whether this counts as consuming a NEW slot: an already-claimed seat is a reconnect (always
                // allowed, exactly as the name-reuse branch is), an unclaimed one is a fresh instance and obeys
                // allowNewSlot. The caller widens that window for a seat that already exists in the live run or the
                // loaded save (CouchCoopLobbyParticipation.DescribeMirrorJoinContext) — that is a RESPAWN of an
                // existing peer, which the game accepts, not a new peer joining mid-run.
                var seatAlreadyClaimed = _nameToSlot.ContainsValue(slot);
                if (!seatAlreadyClaimed && !allowNewSlot)
                {
                    _sessionToSlot.Remove(sessionId);
                    return null;
                }

                reusingClaim = seatAlreadyClaimed;
                if (name is not null)
                {
                    // Re-point the claim: drop any OTHER slot this name held, and any OTHER name holding this slot,
                    // so the name↔slot map stays a bijection (RemoveNameForSlotLocked / the dictionary do one each).
                    _nameToSlot.Remove(name);
                    RemoveNameForSlotLocked(slot);
                    _nameToSlot[name] = slot;
                }

                if (_processBySlot.ContainsKey(slot))
                {
                    CouchCoopLog.Stderr($"headless reuse (netId-bound) slot={slot} pid={SlotPidLocked(slot)} netId={SlotToNetId(slot)} name={name} newSession={sessionId:N}");
                    ReportSlotBound(onSlotBound, slot, name);
                    return new(SlotToPort(slot), NewProcess: false);
                }

                evictNetIdAfterSpawn = SlotToNetId(slot);
                CouchCoopLog.Stderr($"headless netId-bound spawn slot={slot} netId={SlotToNetId(slot)} name={name} session={sessionId:N}");
            }
            else if (name is not null && _nameToSlot.TryGetValue(name, out var claimedSlot))
            {
                slot = claimedSlot;
                // Detach any OTHER session bound to this slot so its WS-close doesn't kill our (re)used process.
                foreach (var sk in _sessionToSlot.Where(p => p.Value == slot && p.Key != sessionId).Select(p => p.Key).ToList())
                    _sessionToSlot.Remove(sk);
                _sessionToSlot[sessionId] = slot;
                CancelBrowserReconnectGraceLocked(slot);
                // The browser is back: this slot is no longer "browser-gone, kept alive mid-run".
                _detachedSlots.Remove(slot);

                if (_processBySlot.ContainsKey(slot))
                {
                    // Headless still live → share it (e.g. a second browser tab with the same name).
                    CouchCoopLog.Stderr($"headless reuse slot={slot} pid={SlotPidLocked(slot)} name={name} newSession={sessionId:N}");
                    // Still a BINDING (this session now owns the slot), so report it: the live instance's netId
                    // may have lost its name override in the meantime (e.g. a lobby disconnect cleared it), and
                    // re-asserting costs one idempotent action.
                    ReportSlotBound(onSlotBound, slot, name);
                    return new(SlotToPort(slot), NewProcess: false);
                }

                // Claimed but the headless died → re-spawn on the SAME slot (same netId) below, so that BETWEEN
                // RUNS the returning player presents the identity the lobby (or the loaded save) knows them by.
                //
                // THIS IS NOT A MID-RUN REJOIN, and it used to claim it was. The comment here read "so the host's
                // run-in-progress rejoin accepts this returning player"; the host does no such thing. Observed on
                // a live host after a seat's process died mid-run and the browser auto-reconnected by name — the
                // replacement instance was spawned on the same slot, carried the same netId 1002, and the host
                // refused it on arrival anyway:
                //
                //   [StartRunLobby (…)] Client 1002 connected but we are already beginning the run!
                //   [ENetHost] Disconnecting client 1002, reason: RunInProgress
                //
                // 1002 WAS a player in that run. Being the run's own netId is not enough: the host admits peers
                // while the lobby is up and stops when the run begins, so a process that is not already connected
                // has no way back in until the host reloads the save. The `runInProgress` gate below is what stops
                // us from spending ~30s of the player's time launching a seat to be refused.
                //
                // Evict any stale peer on this netId after the lock (see evictNetIdAfterSpawn) in case the dead
                // headless's Release never ran (ungraceful drop / no clean WS close).
                reusingClaim = true;
                evictNetIdAfterSpawn = SlotToNetId(slot);
                CouchCoopLog.Stderr($"headless reconnect slot={slot} netId={SlotToNetId(slot)} name={name} session={sessionId:N}");
            }
            else
            {
                // No existing claim for this name → serving it would LAUNCH a new headless. Forbidden mid-run
                // (allowNewSlot:false): the host's run no longer accepts a newly joining peer. The reuse branch
                // above (an existing claim) is unaffected, so a mid-run RECONNECT still works.
                if (!allowNewSlot) return null;
                // New (or anonymous) player → a fully-free slot, else reclaim a claimed-but-dead one. A brand-new
                // player has no netId to keep, so a slot whose port is already owned by something else is simply
                // skipped: they join on the next one instead of failing at all.
                slot = AllocateSlotForNewNameLocked(maxSlot, occupiedSeatPorts);
                if (slot == 0)
                {
                    var pendingSeat = _pendingPeerCleanup
                        .Where(entry => entry.Key >= MinSlot && entry.Key <= maxSlot
                            && !_processBySlot.ContainsKey(entry.Key))
                        .Select(entry => entry.Value)
                        .FirstOrDefault();
                    if (pendingSeat is not null)
                    {
                        ConnectionRegistry.Shared.Fail(sessionId, "seat-cleanup-pending",
                            "A previous client still owns a network seat.",
                            "Retry after the host removes that peer, or restart the host.",
                            pendingSeat.Reason);
                    }
                    // Every slot has a LIVE process. The one refusal a host can actually do something
                    // about: close a window, or raise the lobby cap.
                    return null;
                }
                _sessionToSlot[sessionId] = slot;
                if (name is not null) _nameToSlot[name] = slot;
            }

            // THE MID-RUN LAUNCH GATE. Every branch above that could hand back a LIVE process has already
            // returned, so reaching this line means we are about to start a new game process and walk it up to
            // the host's ENet listener. The host will refuse it: once the run begins it disconnects any client
            // that is not already connected, its own seats included (see the log quoted in the reconnect branch
            // above). Refusing here instead costs the player a second and an accurate sentence, where letting it
            // through costs ~30s of "Joining…" and then the generic "check that game and mod versions match".
            //
            // Scoped as tightly as the defect: this refuses a LAUNCH, never a REUSE — the mid-run browser
            // reconnect to a seat whose process is still playing is the load-bearing path here and returns above,
            // untouched. And RunInProgress reads FALSE on the multiplayer load-saved-run lobby, which is the one
            // screen a departed seat genuinely can come back through, so that flow stays open too.
            if (runInProgress)
            {
                CouchCoopLog.Stderr(
                    $"headless spawn refused slot={slot} netId={SlotToNetId(slot)} name={name}: a run is in progress");
                ConnectionRegistry.Shared.Fail(
                    sessionId,
                    HeadlessDisconnectReason.RunInProgressCode,
                    "The run is already in progress, so this player's game cannot be started for it.",
                    "The host has to reload the saved run to let this player back in.",
                    $"No game process is running for netId {SlotToNetId(slot)} and the host refuses any client that "
                    + "is not already connected once a run has begun, so no new one was launched.");
                // Unwind exactly as the port-owner refusal below does: drop this session, and keep a claim we did
                // not create — the player's seat stays theirs for the rejoin once the host reloads the save.
                _sessionToSlot.Remove(sessionId);
                if (!reusingClaim) RemoveNameForSlotLocked(slot);
                return null;
            }

            // The slot is settled and we are about to SPAWN on it (every reuse branch above has already returned).
            // If its browser port has a foreign owner, this join cannot work: the host hands the browser
            // SlotToPort(slot) and probes that same port, and the seat is no longer allowed to walk away from it.
            // Failing here costs about a second; the alternative is the 75-second deadline and a message that
            // blames the seat's listener. The brand-new-name branch above has already preferred a free port, so
            // reaching this line means the slot could not move — a netId-bound rejoin, a returning name whose
            // claim IS its identity in the host's run, or a lobby in which every seat port is taken.
            if (occupiedSeatPorts.TryGetValue(slot, out var portOwner))
            {
                var verdict = SeatReadinessVerdict.Describe(new SeatReadinessFacts(
                    ExpectedPort: SlotToPort(slot),
                    ReportedPort: 0,
                    PortOwner: portOwner,
                    HostMember: false,
                    NativePhase: null,
                    HeartbeatFresh: false,
                    ListenerResponding: null,
                    ProbeFailure: null,
                    TcpReachability: SeatPortReachability.NotProbed,
                    ConnectedBrowserCount: 0,
                    // No seat was spawned on this slot, so nothing has reported arrivals — "has not said",
                    // which is not the same as "nothing ever reached it" and must not read as one.
                    SeatViewerArrivals: null,
                    ElapsedMs: 0,
                    DeadlineMs: (long)SeatReadyTimeout.TotalMilliseconds));
                var issue = verdict.Issue;
                CouchCoopLog.Stderr(
                    $"headless spawn refused slot={slot} port={SlotToPort(slot)}: {portOwner}");
                ConnectionRegistry.Shared.Fail(sessionId, issue.Code, issue.Summary, issue.Action, issue.Detail);
                // Unwind exactly as the launch-refused path does: drop this session, and only forget the claim if
                // WE just created it — a reconnect's pre-existing claim stays so the player can retry on the same
                // netId once the port is freed.
                _sessionToSlot.Remove(sessionId);
                if (!reusingClaim) RemoveNameForSlotLocked(slot);
                return null;
            }

            if (_pendingPeerCleanup.TryGetValue(slot, out var pendingCleanup))
            {
                ConnectionRegistry.Shared.Fail(sessionId, "seat-cleanup-pending",
                    "A previous client still owns this network seat.",
                    "Retry after the host removes that peer, or restart the host.", pendingCleanup.Reason);
                _sessionToSlot.Remove(sessionId);
                if (!reusingClaim) RemoveNameForSlotLocked(slot);
                return null;
            }

            // The slot (→ netId) is now bound to this player, on BOTH paths above (a reconnect respawn on an
            // existing claim, and a brand-new claim). Report it BEFORE the spawn below so the caller's display-name
            // override is in place while the headless is still loading — the host only builds that player's
            // NRemoteLobbyPlayer nameplate when the instance completes its ENet handshake, ~10-15s from here.
            ReportSlotBound(onSlotBound, slot, name);

            // Publish the active roster (this joiner, every other named slot, and the host's published view of
            // everyone else — see PublishRosterNames) so the headless we're about to launch resolves real display
            // names instead of raw netIds. Written before the process starts so its NullPlatformUtilStrategy reads
            // the fresh file at construction.
            WriteMultiplayerNamesFileLocked(slot, name);

            // The launch is wrapped HERE rather than inside LaunchReal, deliberately: LaunchReal is only
            // reachable with a real game executable, so failure handling written inside it would be
            // unreachable from the unit suite. Wrapping `_launcher(slot)` means the FakeProcess harness
            // exercises both failure shapes — a null return and a throw — which is where the interesting
            // behaviour is.
            IHeadlessProcess? proc;
            try
            {
                // A binding callback can initiate teardown reentrantly while this lock is held.
                if (_disposed || _hostExiting) return null;
                PrepareConnectionLocked(slot, sessionId, routeMode);
                proc = _launcher(slot);
            }
            catch (Exception launchError)
            {
                CouchCoop.Mod.Connections.ConnectionRegistry.Shared.Fail(sessionId, "launch-exception",
                    "The game process could not be launched.", "Check the game installation and retry. Copy this report if it fails again.", launchError.ToString());
                ForgetConnectionLocked(slot);
                // A launcher that THROWS must unwind exactly like one that returns null. Without this the binding
                // made above survives the failure, and the viewer's very next attempt short-circuits at the top of
                // this method to `return SlotToPort(slot)` — handing the browser a port that nothing is listening
                // on, which is a WORSE outcome than the failure it is retrying. Found by the retry leg of
                // BrowserServerRouteTests.AssertJoinFaultReachesTheViewerAsync; the shipped
                // KeyNotFoundException (see ApplyMemoryTuning) was exactly such a throw.
                _sessionToSlot.Remove(sessionId);
                if (!reusingClaim) RemoveNameForSlotLocked(slot);
                throw; // the join handler converts this into a visible `joinRejection: "join-failed"`
            }

            if (proc is null)
            {
                // A null launcher result is not always a mystery. When LaunchReal refused for a missing
                // listener, CouchSeatAvailability names either the known bind failure or a host start that
                // CouchCoop never observed. A genuine Process.Start null keeps the generic sentence.
                var (code, summary, action, detail) = CouchSeatAvailability.UnavailableDetail is { } couchSeatRefusal
                    ? (CouchSeatAvailability.UnavailableCode!,
                        CouchSeatAvailability.UnavailableCode == CouchSeatAvailability.HostTransportNotStartedCode
                            ? CouchSeatAvailability.HostTransportNotStartedSummary : CouchSeatAvailability.IssueSummary,
                        CouchSeatAvailability.UnavailableCode == CouchSeatAvailability.HostTransportNotStartedCode
                            ? CouchSeatAvailability.HostTransportNotStartedAction : CouchSeatAvailability.IssueAction,
                        couchSeatRefusal)
                    : ("launch-refused",
                        "The game process did not start.",
                        "Make sure the host lobby is accepting couch players, then retry.",
                        "The process launcher returned no process handle. No further cause is available.");
                CouchCoop.Mod.Connections.ConnectionRegistry.Shared.Fail(sessionId, code, summary, action, detail);
                ForgetConnectionLocked(slot);
                // Spawn failed: drop this session. Only forget the claim if WE just created it (a new name) —
                // a reconnect's pre-existing claim is left intact so the player can retry on the same netId.
                _sessionToSlot.Remove(sessionId);
                if (!reusingClaim) RemoveNameForSlotLocked(slot);
                return null;
            }
            _processBySlot[slot] = proc;
            QueueOwnedSeatCountChangedLocked();
            if (_ownedConnections.TryGetValue(slot, out var owned))
            {
                owned.Process = proc;
                CouchCoop.Mod.Connections.ConnectionRegistry.Shared.BindProcess(sessionId, proc.Id, owned.Generation);
            }
        }

        // Reconnect respawn: clear any stale ENet peer on this netId now (off the lock), well before the freshly
        // spawned headless finishes loading assets and attempts its handshake (~10-15s) — so the host accepts the
        // same-netId rejoin instead of rejecting it as an IdCollision. No-op if the peer was already evicted.
        if (evictNetIdAfterSpawn is ulong staleNetId)
        {
            try { _evictStalePeer?.Invoke(staleNetId); }
            catch (Exception ex) { CouchCoopLog.Stderr($"evict stale peer netId={staleNetId} failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        return new(SlotToPort(slot), NewProcess: true);
    }

    /// <summary>
    /// Hand the caller the netId this player just bound, plus the name they bound it with, so a display-name
    /// override can be registered before the headless exists (see <see cref="EnsureHeadlessAsync"/>).
    /// <para>
    /// RE-ENTRANCY CONTRACT — read before wiring a callback: this runs INSIDE <c>_lock</c>, deliberately, because
    /// the whole point is to fire before <c>_launcher(slot)</c>. A callback therefore MUST NOT (a) re-enter this
    /// manager (self-deadlock) or (b) block waiting on another thread that can take <c>_lock</c> — notably the
    /// Godot main thread, which enters <see cref="Dispose"/> at game shutdown. The in-repo caller
    /// (CouchCoopWebSocketConnection) satisfies (b) by handing its <c>SetClientName</c> action to the thread pool
    /// instead of blocking on the main-thread marshal. Exceptions are swallowed: a naming callback must never
    /// abort a join.
    /// </para>
    /// </summary>
    private static void ReportSlotBound(Action<ulong, string?>? onSlotBound, int slot, string? name)
    {
        if (onSlotBound is null) return;
        try
        {
            onSlotBound(SlotToNetId(slot), name);
        }
        catch (Exception ex)
        {
            CouchCoopLog.Stderr($"slot-bound callback netId={SlotToNetId(slot)} failed: {ex.GetType().Name}: {ex.Message}");
        }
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
    /// Kill the headless instance owning <paramref name="netId"/> and drop that slot's name claim, returning true
    /// when a live process was actually killed. This is the ZOMBIE REAP: an instance that is up but has no live ENet
    /// connection to the host's game can neither play nor be rejoined, and it squats on the slot so that even a
    /// correctly netId-bound respawn would be short-circuited into sharing the zombie (see the reuse branch of
    /// <see cref="EnsureHeadlessAsync"/>). Clearing it is what makes the next spawn on this seat clean.
    /// <para>
    /// Unlike <see cref="Release"/> — which deliberately KEEPS the name claim so a departing player's netId stays
    /// reserved for their reconnect — this drops the claim, because the point is to leave nothing of the broken
    /// instance behind. Sessions still pointing at the slot are dropped so their later <see cref="Release"/> is a
    /// no-op. No-op (false) for a netId outside the seat guard band or a slot with no process.
    /// </para>
    /// <para>
    /// The range check is the guard band (<see cref="SlotCeiling"/>), NOT the live lobby's current cap: a slot that holds
    /// a process is what makes a reap meaningful, and asking the cap would cost a hop to the game's main thread for a
    /// fact this method does not need. (A cap that has shrunk since the seat was spawned no longer hides a zombie there.)
    /// </para>
    /// </summary>
    public bool ReapSeat(ulong netId)
    {
        if (!TryNetIdToSlot(netId, SlotCeiling, out var slot))
        {
            return false;
        }

        lock (_lock)
        {
            if (_disposed || !_processBySlot.ContainsKey(slot))
            {
                return false;
            }

            CouchCoopLog.Stderr($"reaping stuck headless (up but not connected) slot={slot} netId={netId}");
            // A reap DROPS the claim, unlike Release.
            foreach (var sk in _sessionToSlot.Where(p => p.Value == slot).Select(p => p.Key).ToList())
                _sessionToSlot.Remove(sk);
            _detachedSlots.Remove(slot);
            RemoveNameForSlotLocked(slot);
            // Slot reuse needs immediate termination; a graceful stop would delay it while holding _lock.
            // A zombie has no ENet leave to flush anyway.
            return ShutdownSlotLocked(slot, graceful: false);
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

    /// <param name="occupiedPortSlots">
    /// Slots whose browser port already has a foreign owner. Preferred AGAINST, not forbidden: a new player who
    /// can take another seat should just take it, but when every candidate's port is occupied the honest outcome
    /// is the named <see cref="SeatReadinessVerdict.PortTakenCode"/> failure the caller raises — not "no seat
    /// available", which would send the host looking for a window to close.
    /// </param>
    private int AllocateSlotForNewNameLocked(int maxSlot, IReadOnlyDictionary<int, string>? occupiedPortSlots = null)
    {
        if (occupiedPortSlots is { Count: > 0 })
        {
            var free = PickSlotForNewNameLocked(maxSlot, slot => !_pendingPeerCleanup.ContainsKey(slot) && !occupiedPortSlots.ContainsKey(slot));
            if (free != 0) return free;
        }

        return PickSlotForNewNameLocked(maxSlot, slot => !_pendingPeerCleanup.ContainsKey(slot));
    }

    private int PickSlotForNewNameLocked(int maxSlot, Func<int, bool> acceptable)
    {
        var claimed = _nameToSlot.Values.ToHashSet();
        for (var s = MinSlot; s <= maxSlot; s++)
            if (!_processBySlot.ContainsKey(s) && !claimed.Contains(s) && acceptable(s)) return s;
        for (var s = MinSlot; s <= maxSlot; s++)
            if (!_processBySlot.ContainsKey(s) && acceptable(s)) { RemoveNameForSlotLocked(s); return s; }
        return 0;
    }

    /// <summary>
    /// Kills the headless process for <paramref name="sessionId"/> and frees its slot. Returns the freed
    /// netId (<see cref="SlotToNetId"/>) when it actually kills/frees the slot's process, so the caller can
    /// evict that now-dead peer from the host's ENet server (the host keeps the peer registered after a
    /// SIGKILL, so the next headless reusing the netId would fail its ENet join). Returns null when this is
    /// a no-op: the session has no headless instance, or another session has since taken over the slot
    /// (same-name reconnect / reuse-transfer — that live instance must NOT be evicted).
    /// </summary>
    public ulong? Release(Guid sessionId) => ReleaseForBrowser(sessionId)?.NetId;

    internal PeerCleanupTicket? ReleaseForBrowser(Guid sessionId, long? reconnectTicket = null)
    {
        lock (_lock)
        {
            if (reconnectTicket is { } ticket && !IsBrowserReconnectCurrentLocked(sessionId, ticket)) return null;
            _browserAttempts.Remove(sessionId);
            if (!_sessionToSlot.TryGetValue(sessionId, out var slot)) return null;
            CancelBrowserReconnectGraceLocked(slot);
            _sessionToSlot.Remove(sessionId);
            // Only kill the process if no other session has taken over this slot.
            if (_sessionToSlot.ContainsValue(slot))
            {
                ConnectionRegistry.Shared.RecordDiagnostic(sessionId, "cleanup", "Healthy game retained for another browser using the same seat.");
                return null;
            }
            // KEEP the name→slot claim so the player can reconnect to the SAME netId and land the game's native
            // mid-run rejoin (the host holds their RunState seat keyed by that netId). The claim is reclaimed for
            // a different player only if every slot fills up. We still SIGKILL for immediate slot reuse
            // and return the netId so the caller evicts the now-dead ENet peer, freeing the netId for
            // the reconnecting headless to reuse.
            var stopped = ShutdownSlotLocked(slot, graceful: false);
            ConnectionRegistry.Shared.RecordDiagnostic(sessionId, "cleanup", stopped
                ? "Owned game terminated after its last lobby browser disconnected."
                : "Owned game could not be terminated; its seat remains reserved.");
            if (!stopped) return null;
            // A retry may arrive before the host-side peer eviction finishes. Reserve this netId until
            // eviction is confirmed; the callback itself must run outside _lock.
            if (_evictStalePeer is null) return new PeerCleanupTicket(SlotToNetId(slot), 0);
            var cleanupTicket = new PeerCleanupTicket(SlotToNetId(slot), ++_nextPeerCleanupTicket);
            _pendingPeerCleanup[slot] = new(cleanupTicket.Id, "The previous peer has not yet been removed.");
            return cleanupTicket;
        }
    }

    internal void ConfirmPeerCleanup(PeerCleanupTicket ticket)
    {
        if (ticket.Id == 0 || !TryNetIdToSlot(ticket.NetId, SlotCeiling, out var slot)) return;
        lock (_lock)
            if (_pendingPeerCleanup.TryGetValue(slot, out var pending) && pending.Id == ticket.Id)
                _pendingPeerCleanup.Remove(slot);
    }

    internal bool TryBeginPeerCleanup(PeerCleanupTicket ticket)
    {
        if (ticket.Id == 0) return true;
        if (!TryNetIdToSlot(ticket.NetId, SlotCeiling, out var slot)) return false;
        lock (_lock)
        {
            if (!_pendingPeerCleanup.TryGetValue(slot, out var pending)
                || pending.Id != ticket.Id || pending.InFlight) return false;
            _pendingPeerCleanup[slot] = pending with { InFlight = true };
            return true;
        }
    }

    internal void PeerCleanupFailed(PeerCleanupTicket ticket, Exception exception)
    {
        if (ticket.Id == 0 || !TryNetIdToSlot(ticket.NetId, SlotCeiling, out var slot)) return;
        lock (_lock)
            if (_pendingPeerCleanup.TryGetValue(slot, out var pending) && pending.Id == ticket.Id)
                _pendingPeerCleanup[slot] = pending with { Reason = exception.Message, InFlight = false };
    }

    // A new join is the only retry trigger. This does not add a timer or a game-state poll.
    private void RetryPendingPeerCleanup()
    {
        if (_evictStalePeer is null) return;
        KeyValuePair<int, PeerCleanupPending>[] pending;
        lock (_lock) pending = _pendingPeerCleanup.ToArray();
        foreach (var (slot, state) in pending)
        {
            var ticket = new PeerCleanupTicket(SlotToNetId(slot), state.Id);
            if (!TryBeginPeerCleanup(ticket)) continue;
            try
            {
                _evictStalePeer(ticket.NetId);
                ConfirmPeerCleanup(ticket);
            }
            catch (Exception exception)
            {
                PeerCleanupFailed(ticket, exception);
                CouchCoopLog.Stderr($"peer cleanup still pending netId={ticket.NetId}: {exception.Message}");
            }
        }
    }

    /// <summary>
    /// Mark the slot owning <paramref name="sessionId"/> as DETACHED — its browser disconnected DURING A RUN, but
    /// the headless is intentionally KEPT ALIVE (still ENet-joined to the host's run as its netId) so the browser
    /// reconnects instantly to the live run. The session is dropped (so a later Release for it is a no-op) but the
    /// process and name→slot claim are preserved. No-op if another session still owns the slot (e.g. a second tab)
    /// or the slot has no live process. Called instead of <see cref="Release"/> on a mid-run disconnect.
    /// </summary>
    public void MarkDetached(Guid sessionId) => MarkDetached(sessionId, reconnectTicket: null);

    internal void MarkDetached(Guid sessionId, long? reconnectTicket)
    {
        lock (_lock)
        {
            if (reconnectTicket is { } ticket && !IsBrowserReconnectCurrentLocked(sessionId, ticket)) return;
            _browserAttempts.Remove(sessionId);
            if (!_sessionToSlot.TryGetValue(sessionId, out var slot)) return;
            CancelBrowserReconnectGraceLocked(slot);
            _sessionToSlot.Remove(sessionId);
            ConnectionRegistry.Shared.RecordDiagnostic(sessionId, "cleanup", "Healthy game retained during the run so this browser can reconnect.");
            // Another live session still owns this slot → it's not detached; leave it owned.
            if (_sessionToSlot.ContainsValue(slot)) return;
            // Keep the process + name claim alive; remember to reap it when the run ends.
            if (_processBySlot.ContainsKey(slot))
            {
                _detachedSlots.Add(slot);
                CouchCoopLog.Stderr($"headless detached (kept alive mid-run) slot={slot} pid={SlotPidLocked(slot)} netId={SlotToNetId(slot)}");
            }
        }
    }

    /// <summary>
    /// Reap every DETACHED slot — kill its kept-alive headless and drop its name claim — and return the freed
    /// netIds so the caller can evict the (already game-disconnected) ENet peers. Called once the host has left both
    /// the run and any lobby (the roster observer sees the game on the menu), so kept-alive headless from departed
    /// browsers don't linger as phantom players into the next lobby. Detached slots whose browser already reconnected were removed from
    /// the set by <see cref="EnsureHeadlessAsync"/>, so they're untouched.
    /// </summary>
    public IReadOnlyList<ulong> ReapDetachedSlots()
    {
        lock (_lock)
        {
            if (_detachedSlots.Count == 0) return [];
            var freed = new List<ulong>();
            foreach (var slot in _detachedSlots.ToList())
            {
                CouchCoopLog.Stderr($"reaping detached headless on run-end slot={slot} pid={SlotPidLocked(slot)} netId={SlotToNetId(slot)}");
                RemoveNameForSlotLocked(slot);
                if (ShutdownSlotLocked(slot, graceful: false))
                {
                    foreach (var session in _sessionToSlot.Where(pair => pair.Value == slot).Select(pair => pair.Key).ToList())
                        _sessionToSlot.Remove(session);
                    freed.Add(SlotToNetId(slot));
                }
            }
            _detachedSlots.Clear();
            return freed;
        }
    }

    private void RegisterHostExit()
    {
        if (CouchCoopMod.IsHeadlessClient) return;
        _processExitHandler = (_, _) => Dispose();
        AppDomain.CurrentDomain.ProcessExit += _processExitHandler;
        var registration = HostTermSignal.Select(false,
            CouchCoopMod.EngineAvailable && CouchCoopMod.IsHeadlessDisplay(), RuntimeInformation.IsOSPlatform);
        if (registration == HostTermSignal.Registration.HostCancel)
        {
            var sequence = new HostTermExitSequence(
                stopSeats: StopHostSeatsAsync,
                disarm: DisarmHostCaptureAsync,
                captureEnabled: () => RenderStreamSelf.Enabled,
                seatCount: CountLiveSeatProcesses,
                leave: reason => HeadlessProcessExit.Leave(reason, CouchCoopLog.Info, CouchCoopLog.Stderr,
                    HeadlessProcessExit.PlatformExit, static () => Environment.Exit(0),
                    HeadlessProcessExit.Select(RuntimeInformation.IsOSPlatform)));
            _termSignal = HostTermSignal.Register(sequence);
        }
        else if (registration == HostTermSignal.Registration.HostQuit)
        {
            var sequence = new HostTermQuitSequence(
                post: GameDeferred.PostQuitReplay,
                beginExit: CouchCoopMod.BeginHostExit,
                quit: () =>
                {
                    var game = MegaCrit.Sts2.Core.Nodes.NGame.Instance;
                    if (game is null)
                    {
                        CouchCoopLog.Info("windowed host SIGTERM: game unavailable — waiting for the force-exit backstop.");
                        return;
                    }
                    game.Quit();
                });
            _termSignal = HostTermSignal.Register(sequence);
        }
    }

    private Task? _hostCaptureDisarm;

    private Task DisarmHostCaptureAsync()
    {
        BeginHostExit();
        lock (_lock) return _hostCaptureDisarm ?? Task.CompletedTask;
    }

    /// <summary>Signals every live seat once without waiting, freeing slots or disposing process handles.</summary>
    internal void BeginHostExit()
    {
        var signalled = 0;
        lock (_lock)
        {
            if (_hostExiting) return;
            if (CouchCoopMod.EngineAvailable)
            {
                // Headless TERM exits directly. Admit its disarm before sealing the queue; the windowed
                // quit prefix instead starts disarm synchronously on the main thread after sealing it.
                _hostCaptureDisarm = CouchCoopMod.BeginHostExit(
                    !CouchCoopMod.HostExiting && RenderStreamSelf.Enabled && CouchCoopMod.IsHeadlessDisplay()
                        ? RenderStreamCaptureQuit.DisarmDeferredAsync : null);
            }
            _hostExiting = true;
            _phoneTexturePrepareStop.Cancel();
            _hostExitStarted = Stopwatch.GetTimestamp();
            foreach (var slot in _browserReconnectPending.Keys.ToArray()) CancelBrowserReconnectGraceLocked(slot);
            foreach (var process in _processBySlot.Values)
            {
                try
                {
                    if (process.HasExited) continue;
                    signalled++;
                    process.RequestGracefulStop();
                }
                catch
                {
                    // A failed signal cannot prevent the other seats being asked to stop; their watchdogs remain.
                }
            }
        }

        CouchCoopLog.Stderr($"headless host exit: asked {signalled} seat(s) to stop.");
    }

    // Keep signal registrations alive until direct exit; Dispose also unregisters them.
    internal Task StopHostSeatsAsync()
    {
        BeginHostExit();
        lock (_lock) return _hostExitTask ??= Task.Run(FinishHostExitAsync);
    }

    public void Dispose()
    {
        var stop = StopHostSeatsAsync();
        // Never hold _lock while waiting: ProcessExit, browser teardown and seat status callbacks also take it.
        stop.GetAwaiter().GetResult();
        _termSignal?.Dispose();
        if (_processExitHandler is not null) AppDomain.CurrentDomain.ProcessExit -= _processExitHandler;
        HeadlessConnectionControl.Shared.StatusChanged -= OnChildStatus;
    }

    private async Task FinishHostExitAsync()
    {
        IHeadlessProcess[] seats;
        lock (_lock) seats = _processBySlot.Values.ToArray();
        var remaining = GracefulStopTimeout - Stopwatch.GetElapsedTime(_hostExitStarted);
        if (remaining > TimeSpan.Zero && seats.Length > 0)
        {
            using var deadline = new CancellationTokenSource(remaining);
            try
            {
                await Task.WhenAll(seats.Select(process => WaitForHostSeatExitAsync(process, deadline.Token)))
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }
        // All seats were signalled before any kill. Do not spend another per-seat wait confirming a kill here.
        foreach (var process in seats)
        {
            try
            {
                if (!process.HasExited)
                {
                    if (process is IHeadlessProcessExitSignal signal) signal.KillForHostExit();
                    else process.Kill();
                }
            }
            catch (Exception exception) { CouchCoopLog.Stderr("headless host exit kill failed: " + exception.Message); }
            finally { try { process.Dispose(); } catch { } }
        }
        _windowsSeatJob.Dispose();
        lock (_lock)
        {
            _disposed = true;
            _processBySlot.Clear();
            _nameToSlot.Clear();
            _sessionToSlot.Clear();
            _detachedSlots.Clear();
            _pendingPeerCleanup.Clear();
            foreach (var slot in _ownedConnections.Keys.ToArray()) ForgetConnectionLocked(slot);
            QueueOwnedSeatCountChangedLocked();
        }
    }

    private static async Task WaitForHostSeatExitAsync(IHeadlessProcess process, CancellationToken token)
    {
        try
        {
            if (!process.HasExited && process is IHeadlessProcessExitSignal signal)
                await signal.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch { /* An unusable exit notification still reaches the hard-kill fallback. */ }
    }

    /// <summary>
    /// Drop the dead PROCESS handle for any slot whose headless has exited (orphaned/crashed, or its WS torn
    /// down without reaching <see cref="Release"/>). KEEPS the slot's name→slot claim so a same-name reconnect
    /// re-spawns on the same slot/netId (the reconnect-identity contract). Caller holds _lock.
    /// </summary>
    private void ReapDeadSlotsLocked()
    {
        List<int>? dead = null;
        foreach (var kv in _processBySlot)
        {
            bool exited;
            try { exited = kv.Value.HasExited; }
            catch { exited = true; } // process handle gone → treat as dead
            if (exited) (dead ??= []).Add(kv.Key);
        }
        if (dead is null) return;
        foreach (var slot in dead)
        {
            CouchCoopLog.Stderr($"headless reaping dead slot={slot}");
            // Drop any sessions still pointing at this dead slot so their later Release is a no-op. The name
            // claim is intentionally retained so the player keeps the same netId on reconnect.
            foreach (var sk in _sessionToSlot.Where(p => p.Value == slot).Select(p => p.Key).ToList())
                _sessionToSlot.Remove(sk);
            ShutdownSlotLocked(slot, graceful: false); // already exited; just dispose the handle
        }
    }

    /// <summary>
    /// Hand this manager the host's view of who is in the session (netId → resolved display name), so the roster
    /// it publishes to the seats names EVERYONE the host can name — not just the couch slots it allocated.
    /// <para>
    /// A seat resolves names through <c>NullPlatformUtilStrategy</c>, which knows only
    /// <see cref="MultiplayerNamesFile"/>. So the host itself (netId = its SteamID64 on a Steam-hosted session)
    /// and any genuine remote Steam friend are un-nameable on a seat unless they are in that file — which is why
    /// a seat used to render the host as a 17-digit number. See
    /// <see cref="CouchCoopLobbyParticipation.RosterNames"/> for where the names come from.
    /// </para>
    /// <para>
    /// Rewrites the file only when the roster actually changes something, so this is cheap enough to call on every
    /// browser join message and on every host-side roster change.
    /// </para>
    /// </summary>
    public void PublishRosterNames(IReadOnlyList<(ulong NetId, string Name)> roster)
    {
        if (roster.Count == 0)
        {
            return;
        }

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            var changed = false;
            foreach (var (netId, rawName) in roster)
            {
                var name = NormalizeName(rawName);
                if (name is null)
                {
                    continue;
                }

                if (!_publishedNames.TryGetValue(netId, out var known) || !string.Equals(known, name, StringComparison.Ordinal))
                {
                    _publishedNames[netId] = name;
                    changed = true;
                }
            }

            if (changed)
            {
                WriteMultiplayerNamesFileLocked(newSlot: 0, newName: null);
            }
        }
    }

    /// <summary>
    /// Write the active co-op name roster to <see cref="MultiplayerNamesFile"/> in the host's user directory, in the
    /// game's <c>mp_names.json</c> format (<c>[{"net_id":1002,"name":"tess"}]</c>). Real-launcher only (skipped
    /// under the test launcher, which leaves <c>_gameExe</c> null, so unit tests never touch the filesystem;
    /// <see cref="BuildMultiplayerNameEntries"/> is where the content itself is tested). Caller holds
    /// <c>_lock</c>. Best-effort: a write failure only means a headless falls back to showing raw netIds.
    /// Anonymous joins (no name) are omitted and render as their netId.
    /// <para>
    /// This is also the write side of the mod's DURABLE netId→name roster, and it must stay accurate: the file
    /// outlives the host process and is the only place a player's chosen name is persisted (the game's save has
    /// NetIds but no names), so it is what lets a RELOADED saved multiplayer run label its seats instead of showing
    /// "Player 1003". Republishing the whole roster before every spawn — not just the joiner — is what keeps that
    /// map complete. Never blank the file to "clean up" stale entries; see <see cref="MultiplayerNamesFile"/>.
    /// </para>
    /// </summary>
    private void WriteMultiplayerNamesFileLocked(int newSlot, string? newName)
    {
        if (_gameExe is null)
        {
            return;
        }

        try
        {
            var path = MultiplayerNameStore.ResolveWritePath();
            if (path is null) return;
            var entries = BuildMultiplayerNameEntries(
                joiningNetId: newSlot >= MinSlot ? SlotToNetId(newSlot) : null,
                joiningName: newName,
                claimedSlotNames: _nameToSlot.Select(kv => (SlotToNetId(kv.Value), kv.Key)).ToList(),
                publishedNames: _publishedNames,
                existingEntries: ReadMultiplayerNames());

            MultiplayerNameStore.Write(path, entries);
        }
        catch (Exception ex)
        {
            CouchCoopLog.Warn($"failed writing {MultiplayerNamesFile}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The content of <see cref="MultiplayerNamesFile"/>, in descending order of authority. Pure so the merge order
    /// is testable without a game install.
    /// <list type="number">
    /// <item>the seat being bound right now (<paramref name="joiningNetId"/>), which is not in the claim map yet;</item>
    /// <item>every live name→slot CLAIM — the browser-chosen names this host allocated;</item>
    /// <item>the host's published roster (itself + remote players; see <see cref="PublishRosterNames"/>) — BELOW
    /// the claims, because a claim is the name that player typed for this seat, while the roster is the host's
    /// resolution of the same seat and may lag it by a state tick;</item>
    /// <item>whatever the file already said, so entries this session knows nothing about SURVIVE. The file is the
    /// only persistent netId→name memory (the save stores NetIds only), so a rewrite that dropped them would erase
    /// the labels a reloaded saved run is relabelled from — see <see cref="MultiplayerNamesFile"/> on why staleness
    /// here is the intended fallback rather than a hazard.</item>
    /// </list>
    /// </summary>
    internal static List<MultiplayerNameEntry> BuildMultiplayerNameEntries(
        ulong? joiningNetId,
        string? joiningName,
        IReadOnlyList<(ulong NetId, string Name)> claimedSlotNames,
        IReadOnlyDictionary<ulong, string> publishedNames,
        IReadOnlyDictionary<ulong, string> existingEntries)
    {
        var entries = new List<MultiplayerNameEntry>();
        var seen = new HashSet<ulong>();

        void Add(ulong netId, string? rawName)
        {
            var name = NormalizeName(rawName);
            if (name is null || !seen.Add(netId))
            {
                return;
            }

            entries.Add(new MultiplayerNameEntry { net_id = netId, name = name });
        }

        if (joiningNetId is ulong joining)
        {
            Add(joining, joiningName);
        }

        foreach (var (netId, name) in claimedSlotNames)
        {
            Add(netId, name);
        }

        foreach (var (netId, name) in publishedNames)
        {
            Add(netId, name);
        }

        foreach (var (netId, name) in existingEntries)
        {
            Add(netId, name);
        }

        return entries;
    }

    // Matches the game's NullMultiplayerName record shape (snake_case net_id) so NullPlatformUtilStrategy parses it.
    internal sealed class MultiplayerNameEntry
    {
        [JsonPropertyName("net_id")] public ulong net_id { get; set; }
        [JsonPropertyName("name")] public string name { get; set; } = "";
    }

    /// <summary>
    /// Read the shared <c>mp_names.json</c> roster (host-written before spawning each headless) into a
    /// netId→display-name map. Empty on a missing/unreadable/malformed file. Existing legacy files migrate to
    /// the host's user directory only when its canonical map is absent. A running
    /// headless instance (which has no <see cref="HeadlessClientManager"/> of its own) calls this to re-apply a
    /// LATER joiner's name as a local <c>SetClientName</c> override — the game itself only reads the file once at
    /// startup, so an already-running headless would otherwise render a newcomer as their raw netId.
    /// </summary>
    public static IReadOnlyDictionary<ulong, string> ReadMultiplayerNames() => MultiplayerNameStore.Read();

    /// <summary>
    /// The display name currently CLAIMING <paramref name="slot"/>, or null when it is unclaimed. Caller
    /// holds <c>_lock</c>.
    /// </summary>
    /// <remarks>
    /// Extracted from <see cref="RemoveNameForSlotLocked"/> (which now calls it) because the host
    /// connectivity log needs the same scan without the removal — and because several of its call sites sit
    /// immediately BEFORE a claim-clearing line, where reading the name afterwards silently degrades every
    /// message to "A player".
    /// </remarks>
    private string? ClaimedNameForSlotLocked(int slot)
    {
        foreach (var kv in _nameToSlot)
        {
            if (kv.Value == slot)
            {
                return kv.Key;
            }
        }

        return null;
    }

    private void RemoveNameForSlotLocked(int slot)
    {
        var name = ClaimedNameForSlotLocked(slot);
        if (name is not null) _nameToSlot.Remove(name);
    }

    /// <summary>
    /// The OS process id of the seat currently on <paramref name="slot"/>, for the lifecycle log lines that have to
    /// be reconcilable with an OS-level crash report. <c>headless spawned</c> records the pid once at launch, but a
    /// seat is REUSED across reconnects and torn down later, so across a long session there was no line tying a pid
    /// back to the slot it belonged to — which is exactly what defeated an external crash report (issue #3).
    ///
    /// Never throws: a seat's identity in a log line is not worth failing a join or a teardown over, and
    /// <see cref="IHeadlessProcess.Id"/> reads through a handle that can go away underneath us — the surrounding
    /// process inspection guards the same way. Caller holds <c>_lock</c>.
    /// </summary>
    private string SlotPidLocked(int slot)
    {
        if (!_processBySlot.TryGetValue(slot, out var proc)) return "none";
        try { return proc.Id.ToString(CultureInfo.InvariantCulture); }
        catch { return "unknown"; }
    }

    /// <summary>
    /// Stop the process for <paramref name="slot"/> and remove its bookkeeping. When
    /// <paramref name="graceful"/> is set, first asks the process to leave ENet cleanly (SIGTERM) so
    /// the host drops its peer (no phantom lobby player) and only escalates to SIGKILL if it doesn't
    /// exit within <see cref="GracefulStopTimeout"/>. Caller holds _lock; the brief blocking wait runs
    /// under the lock, which is acceptable on the rare teardown path. Returns false if no such slot.
    /// </summary>
    private bool ShutdownSlotLocked(int slot, bool graceful)
    {
        if (_hostExiting) return false; // Host exit owns the common deadline and process handles now.
        CancelBrowserReconnectGraceLocked(slot);
        if (!_processBySlot.TryGetValue(slot, out var proc)) return false;
        if (_ownedConnections.TryGetValue(slot, out var owned) && owned.Quarantined)
        {
            // A failed termination or peer eviction leaves this slot unsafe to reuse. Keep its process handle and
            // identity until a later cleanup proves both sides have been released.
            return false;
        }
        try
        {
            bool alreadyExited;
            try { alreadyExited = proc.HasExited; }
            catch
            {
                if (owned is not null) QuarantineLocked(owned, "The client process could not be inspected during shutdown.");
                return false;
            }

            if (!alreadyExited && graceful && proc.RequestGracefulStop())
            {
                // Poll for a clean exit (the headless flushing its ENet leave to the host). If it
                // doesn't exit in time, fall through to a hard kill below.
                var deadline = DateTime.UtcNow + GracefulStopTimeout;
                while (DateTime.UtcNow < deadline)
                {
                    try { if (proc.HasExited) { alreadyExited = true; break; } }
                    catch { alreadyExited = true; break; }
                    Thread.Sleep(50);
                }
            }

            if (!alreadyExited)
            {
                try
                {
                    if (!proc.HasExited) proc.Kill();
                    if (!proc.HasExited)
                    {
                        if (owned is not null) QuarantineLocked(owned, "The forced shutdown request did not terminate the client process.");
                        return false;
                    }
                }
                catch (Exception exception)
                {
                    if (owned is not null) QuarantineLocked(owned, $"The forced shutdown request failed: {exception.Message}");
                    return false;
                }
            }
        }
        catch
        {
            if (owned is not null) QuarantineLocked(owned, "The client shutdown did not complete.");
            return false;
        }
        _processBySlot.Remove(slot);
        _detachedSlots.Remove(slot);
        QueueOwnedSeatCountChangedLocked();
        ForgetConnectionLocked(slot);
        proc.Dispose();
        return true;
    }

    /// <summary>
    /// Publish process ownership changes without invoking foreign code under <see cref="_lock"/>. A generation
    /// accompanies the count because an old queued zero may run after a replacement seat has already been added;
    /// consumers ignore such stale notifications. Detached seats remain in <see cref="_processBySlot"/> and
    /// therefore continue to demand hosting supervision until they are actually reaped.
    /// </summary>
    private void QueueOwnedSeatCountChangedLocked()
    {
        var count = _processBySlot.Count;
        if (count == _publishedOwnedSeatCount)
        {
            return;
        }

        _publishedOwnedSeatCount = count;
        var generation = ++_ownedSeatDemandGeneration;
        var callback = _ownedSeatCountChanged;
        if (callback is null)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                callback(count, generation);
            }
            catch (Exception exception)
            {
                CouchCoopLog.Stderr(
                    $"owned-seat demand callback failed: {exception.GetType().Name}: {exception.Message}");
            }
        });
    }

    /// <summary>
    /// The game argument every couch seat is launched with. Everything that used to travel on the command line
    /// (<c>-fastmp join</c>, <c>--clientId N</c>) is now environment-driven and re-materialized inside the seat by
    /// <see cref="Patches.CommandLineOverridePatch"/>. A visible <c>-fastmp</c> is exactly what made a normally
    /// hosted session look like the local-multiplayer test path, and argv is unreliable in the embedded host.
    /// </summary>
    internal const string SeatHeadlessArgument = "--headless";

    /// <summary>
    /// Where a seat writes its log when it was launched with NO user-dir isolation, relative to the HOST's user
    /// directory — which, in exactly that case, is also the seat's.
    /// </summary>
    /// <param name="hostLogPath">
    /// <see cref="Connections.ConnectionRegistry.HostLogPath"/>, i.e. <c>&lt;userDir&gt;/logs/godot.log</c>.
    /// The user dir is taken from it rather than resolved again so there is ONE answer to "where does this
    /// process keep its files", and so this stays pure. <see langword="null"/> (a host that never resolved a
    /// log path) yields null and the seat launches exactly as it did before.
    /// </param>
    /// <remarks>
    /// Under <c>couch-coop/</c> because everything this mod creates in the user profile lives there, and beside
    /// rather than inside <c>headless-slots/</c> because that directory holds isolated USER DIRS — this is one
    /// file, and a reader who finds it there must not think isolation happened.
    /// </remarks>
    internal static string? SeatLogPath(string? hostLogPath, int slot)
    {
        if (string.IsNullOrWhiteSpace(hostLogPath)) return null;
        var logsDirectory = Path.GetDirectoryName(hostLogPath);
        var userDirectory = string.IsNullOrEmpty(logsDirectory) ? null : Path.GetDirectoryName(logsDirectory);
        if (string.IsNullOrEmpty(userDirectory)) return null;
        return Path.Combine(
            userDirectory, "couch-coop", "seat-logs", $"slot-{slot.ToString(CultureInfo.InvariantCulture)}.log");
    }

    /// <summary>
    /// The game arguments for one seat: <see cref="SeatHeadlessArgument"/>, plus <c>--log-file</c> when this
    /// seat has to be told where to write.
    /// </summary>
    /// <remarks>
    /// <para>
    /// WHY THIS IS NOT A CONSTANT ANY MORE. Godot's file logger TRUNCATES its log file on every process start
    /// (<c>RotatedFileLogger::rotate_file</c>, called from its constructor, reopens the path with
    /// <c>FileAccess::WRITE</c>). With an isolated <c>user://</c> per seat that only ever affects the seat's own
    /// file. WITHOUT isolation — macOS, where Godot derives <c>user://</c> from <c>$HOME</c> alone — every seat
    /// spawn reopens and truncates the HOST's live <c>user://logs/godot.log</c>, which is why the macOS bug
    /// report that started this work arrived with no log to attach: by the time the player went looking, three
    /// seats had erased it.
    /// </para>
    /// <para>
    /// <c>--log-file</c> REPLACES the default logger rather than adding to it (Godot 4.5
    /// <c>main/main.cpp</c>: the project's <c>debug/file_logging</c> logger is only installed when no
    /// <c>--log-file</c> was given), so a seat pointed at its own file never opens the host's at all. The path
    /// is opened with filesystem access, so an absolute path outside <c>user://</c> is allowed; rotation is
    /// disabled for an overridden path, so the seat's file is the only one that appears.
    /// </para>
    /// <para>
    /// QUOTED, because the macOS user dir contains a space (<c>~/Library/Application Support/…</c>) and
    /// <see cref="ProcessStartInfo.Arguments"/> is a command line, not an argv. A path containing a double
    /// quote cannot be quoted this way and is refused outright — a seat with no <c>--log-file</c> is the
    /// behaviour we already had, while a mis-split command line would be a seat that does not launch.
    /// </para>
    /// </remarks>
    internal static string SeatGameArguments(string? seatLogPath, string? hostForceSteam = null)
    {
        var arguments = SeatHeadlessArgument;
        if (hostForceSteam is { } steam && ForceSteamValue.IsMatch(steam))
        {
            arguments += $" --force-steam {steam}";
        }

        return string.IsNullOrWhiteSpace(seatLogPath) || seatLogPath.Contains('"', StringComparison.Ordinal)
            ? arguments
            : $"{arguments} --log-file \"{seatLogPath}\"";
    }

    /// <summary>
    /// The host's own <c>--force-steam</c> value, or null when it was launched without one (every normal launch).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A SEAT RUNS ON THE PLATFORM ITS HOST RUNS ON. A seat is launched with <c>--headless</c> and nothing else, so it
    /// takes the game's default and initialises Steam. Under a host that was started with <c>--force-steam off</c>
    /// (a test or QA host, or a player who runs without the Steam client's overlay) that seat is the only process on
    /// the machine talking to Steam, with a profile seeded from the host's <c>default/</c> one and an EMPTY
    /// <c>steam/&lt;id&gt;/</c>: the game then treats its empty local saves as newer and overwrites the account's
    /// Steam remote store with them — and with no "mods warning seen" in that empty profile it loads no mods, so
    /// nothing of CouchCoop (its cloud isolation guard included) is there to stop it. Observed on a QA host.
    /// Handing the host's value on keeps the seat on the host's profile and off the cloud.
    /// </para>
    /// <para>
    /// Read through the game's own <c>CommandLineHelper</c>, i.e. exactly the value the host's game acted on (the
    /// override table is empty on a host, so the lookup falls through to its real command line). Never throws: a
    /// Godot-less host gets null, which is the launch that shipped.
    /// </para>
    /// </remarks>
    internal static string? HostForceSteamValue()
    {
        try
        {
            return MegaCrit.Sts2.Core.Helpers.CommandLineHelper.TryGetValue("force-steam", out var value)
                ? value?.Trim()
                : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    // A value is passed on only if it is one plain token; anything else would be a command line we did not mean.
    private static readonly System.Text.RegularExpressions.Regex ForceSteamValue = new(
        "^[A-Za-z0-9_-]{1,16}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// True once any seat on this host has been launched WITHOUT user-dir isolation, i.e. into the host's own
    /// Godot profile.
    /// </summary>
    /// <remarks>
    /// Process-wide and one-way, because the condition is a property of the platform rather than of a seat.
    /// Read where a failure has to explain itself: without isolation the host cannot pin which copy of this mod
    /// a seat loads (<see cref="HeadlessSeatModSelection"/> only runs over a seat's OWN settings file), so a
    /// machine with two installed copies can produce <c>seat-build-mismatch</c> for a reason the generic detail
    /// does not name.
    /// </remarks>
    internal static bool SeatsShareTheHostProfile => Volatile.Read(ref _seatsShareTheHostProfile) != 0;

    private static int _seatsShareTheHostProfile;

    /// <summary>
    /// <see cref="SeatLogPath"/> for this host, with its directory created so the seat has somewhere to write
    /// and the host something to read back.
    /// </summary>
    /// <remarks>
    /// Godot would create the directory itself, but the host is the one that records this path as the seat's
    /// log SOURCE before the process exists — so it creates it, and answers null if it cannot. Null means the
    /// seat launches with no <c>--log-file</c>, which is exactly the behaviour that shipped; a thrown launch
    /// would be a seat nobody gets.
    /// </remarks>
    private static string? PrepareSeatLogPath(int slot)
    {
        var path = SeatLogPath(Connections.ConnectionRegistry.HostLogPath, slot);
        if (path is null) return null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return path;
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            CouchCoopLog.Stderr($"headless seat log dir unavailable slot={slot} path={path}: "
                + $"{exception.GetType().Name}: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// The couch-coop environment a seat process is launched with. Pure (no process/Godot state beyond the host
    /// PID) so the launch contract is unit-testable.
    /// </summary>
    /// <param name="slot">Seat slot (2 upwards; see <see cref="MaxSlot"/> for where the range ends).</param>
    /// <param name="port">The seat's browser-server port.</param>
    /// <param name="netId">The seat's netId — becomes the faked <c>clientId</c> arg inside the seat.</param>
    /// <param name="hostNetId">
    /// The netId the HOST answers to. 1 for an ENet-only host; the host's SteamID64 when the session is
    /// Steam-hosted, in which case the seat must be told, because <c>ENetClient.HostNetId</c> is hardcoded to 1
    /// and every heartbeat echo would otherwise throw (see <see cref="Patches.HostNetIdPatch"/>).
    /// </param>
    /// <param name="hostPid">The host process id, for the seat's crash-proof self-reaper.</param>
    /// <param name="hostModBuild">
    /// The HOST's own CouchCoop build (<see cref="Connections.CouchCoopModBuildIdentity.Current"/>), which the
    /// seat compares against its own before it does anything else. A developer machine can have two copies of
    /// this mod installed — the local deploy and a Steam Workshop subscription — and the game picks between them
    /// per process, so "the host and its seats are the same build" is not something either side can assume.
    /// Passed in rather than read here so the launch contract stays pure and testable.
    /// </param>
    internal static IReadOnlyDictionary<string, string> SeatLaunchEnvironment(
        int slot,
        int port,
        ulong netId,
        ulong hostNetId,
        int hostPid,
        string hostModBuild)
        => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["COUCHCOOP_PREFERRED_PORT"] = port.ToString(CultureInfo.InvariantCulture),
            ["COUCHCOOP_HEADLESS_CLIENT"] = "1",
            ["COUCHCOOP_HEADLESS_SLOT"] = slot.ToString(CultureInfo.InvariantCulture),
            // Stamp our (host) PID so the headless's HeadlessHostWatchdog can self-terminate if the host dies
            // without reaping it (notably a host crash, which bypasses Dispose/Release) — no orphaned instances.
            ["COUCHCOOP_HOST_PID"] = hostPid.ToString(CultureInfo.InvariantCulture),
            // Replaces "--clientId <N>" on the command line.
            ["COUCHCOOP_CLIENT_ID"] = netId.ToString(CultureInfo.InvariantCulture),
            ["COUCHCOOP_HOST_NETID"] = hostNetId.ToString(CultureInfo.InvariantCulture),
            // The host's mod build, so the seat can refuse to be a different one. See HeadlessSeatBuildGuard.
            [Connections.CouchCoopModBuildIdentity.HostBuildEnvironmentVariable] = hostModBuild,
            // Explicit rather than implied: the game's FastMpJoin hardcodes 127.0.0.1:33771, and so do we, but
            // stating it means the seat's join target is visible in the process environment and can be redirected
            // without a rebuild (COUCHCOOP_JOIN_HOST is honored by every modded client).
            ["COUCHCOOP_JOIN_HOST"] = $"127.0.0.1:{CouchCoopHostTransport.EnetPort.ToString(CultureInfo.InvariantCulture)}",
        };

    /// <summary>
    /// Allocator / GC settings a seat is launched with. Separate from <see cref="SeatLaunchEnvironment"/> because
    /// these are TUNING, not contract: the seat joins and plays identically without them, and a profiling run
    /// overrides any of them by exporting its own value on the host (see the apply rule in <c>LaunchReal</c>).
    ///
    /// Limit retained allocator arenas, let large native allocations be released independently, and ask the CLR
    /// to favour a tighter heap over collection throughput.
    ///
    /// Pure, so the launch contract stays unit-testable.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> SeatMemoryTuningEnvironment()
        => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["MALLOC_ARENA_MAX"] = "2",
            ["MALLOC_MMAP_THRESHOLD_"] = "131072",
            ["DOTNET_GCConserveMemory"] = "5",
        };

    /// <summary>
    /// Fill <see cref="SeatMemoryTuningEnvironment"/> into a seat's launch environment, but ONLY for keys the
    /// launching environment left unset — <c>psi.EnvironmentVariables</c> starts as a copy of this process's
    /// environment, so an operator-provided allocator or GC setting remains authoritative.
    ///
    /// <para>MUST use <c>ContainsKey</c>, never a read-and-test. On .NET, `ProcessStartInfo.EnvironmentVariables`
    /// is a `StringDictionaryWrapper` whose indexer GETTER forwards to a `Dictionary&lt;string, string&gt;`
    /// indexer — so reading an absent key THROWS `KeyNotFoundException` instead of returning null, unlike the
    /// classic `StringDictionary` it is typed as. Getting that wrong threw out of `LaunchReal` for the normal
    /// case (the variable is not set) and broke seat spawning outright, surfacing at the browser as
    /// `invalid-action-message: The given key 'MALLOC_ARENA_MAX' was not present in the dictionary`.</para>
    /// </summary>
    internal static void ApplyMemoryTuning(ProcessStartInfo psi)
    {
        ArgumentNullException.ThrowIfNull(psi);
        foreach (var kv in SeatMemoryTuningEnvironment())
        {
            if (!psi.EnvironmentVariables.ContainsKey(kv.Key))
            {
                psi.EnvironmentVariables[kv.Key] = kv.Value;
            }
        }
    }

    private IHeadlessProcess? LaunchReal(int slot)
    {
        var netId = SlotToNetId(slot);
        var port = SlotToPort(slot);
        // A seat joins over ENet. If this host has no ENet listener (Steam-only session: dual hosting disabled, or
        // its side failed to bind) the seat would boot, dial 127.0.0.1:33771 and hang until its readiness timeout.
        // Refuse loudly instead — the viewer gets the "no seat available" path immediately.
        if (!CouchCoopHostTransport.MaySpawnCouchSeat)
        {
            CouchCoopHostTransport.NoteHostStartNotObserved();
            CouchCoopLog.Stderr(
                $"headless launch refused slot={slot}: this host has no ENet listener for couch seats "
                + $"(dual={CouchCoopHostTransport.IsDual}). A seat can only join a host that is running the ENet side "
                + $"on port {CouchCoopHostTransport.EnetPort}.");
            // The name is read under the caller's lock: _launcher is only ever invoked from inside _lock.
            return null;
        }

        var hostNetId = CouchCoopHostTransport.HostNetId;

        // Isolate the Godot user dir per slot so instances don't interleave into one godot.log or overwrite each
        // other's files. Godot's STS2 custom user dir resolves via XDG_DATA_HOME on Linux and APPDATA on Windows;
        // the seeder (under user://couch-coop/headless-slots/) links the shared caches and RE-SEEDS the profile
        // from the host on every spawn, so this NEW instance inherits the host's current language / fps / fast
        // mode. This is the only call site, which is why re-seeding here can never disturb a reused live
        // instance. Best-effort: if the slot dir can't be prepared we launch without isolation (shared user dir).
        //
        // RESOLVED BEFORE THE COMMAND LINE IS BUILT, because the answer decides it: a seat with no isolation of
        // its own must be handed an explicit --log-file, or starting it truncates the host's live log.
        //
        // The mods the host switched off for its seats are resolved HERE and handed in as rows, because the
        // seeder is source-linked into the game-free macOS suite and the inventory behind them is not. Read per
        // spawn, so a change in the panel applies to the next seat; a seat already running keeps what it
        // launched with. Never throws — a failure is an empty list, i.e. every mod on.
        var preparedUserDir = HeadlessUserDirSeeder.Prepare(slot, SeatModSelectionService.Shared.HostChosenSeatRows());
        var seatLogPath = preparedUserDir is null
            ? PrepareSeatLogPath(slot)
            : Path.Combine(preparedUserDir.SlotUserDir, "logs", "godot.log");
        var gameArgs = SeatGameArguments(preparedUserDir is null ? seatLogPath : null, _hostForceSteam.Value);
        CouchCoopLog.Stderr($"headless launching slot={slot} port={port} netId={netId} hostNetId={hostNetId} exe={_gameExe}");

        var psi = HeadlessGameStartInfo(_gameExe!, gameArgs, _headlessWrapper);

        foreach (var kv in SeatLaunchEnvironment(
            slot, port, netId, hostNetId, Environment.ProcessId, Connections.CouchCoopModBuildIdentity.Current))
        {
            psi.EnvironmentVariables[kv.Key] = kv.Value;
        }
        ApplyConnectionEnvironmentLocked(slot, psi);
        ApplyMemoryTuning(psi);
        // Give each headless its OWN spirectl bridge endpoint so it doesn't steal the host's default endpoint, or
        // another host's seat of the same slot. Unix-like hosts use a Unix socket; Windows uses spirectl's
        // named-pipe transport.
        var bridgeEndpoint = SpirectlBridgeEndpointEnvironment(
            slot,
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
            preparedUserDir?.HostUserDir ?? HeadlessUserDirSeeder.ResolveHostUserDir(),
            Environment.GetEnvironmentVariable(SeatBridgeSocketDirEnvironmentVariable));
        CouchCoopLog.Stderr($"headless bridge slot={slot} endpoint="
            + (bridgeEndpoint["SPIRECTL_BRIDGE_SOCKET_PATH"] ?? bridgeEndpoint["SPIRECTL_BRIDGE_PIPE_NAME"]));
        foreach (var kv in bridgeEndpoint)
        {
            if (kv.Value is null)
            {
                psi.EnvironmentVariables.Remove(kv.Key);
            }
            else
            {
                psi.EnvironmentVariables[kv.Key] = kv.Value;
            }
        }
        if (preparedUserDir is not null)
        {
            foreach (var kv in preparedUserDir.EnvironmentVariables)
            {
                psi.EnvironmentVariables[kv.Key] = kv.Value;
            }
        }
        else
        {
            // "Best-effort" used to mean "silently". A seat launched with no isolation runs fine, but every
            // player on this machine then writes into ONE settings/save profile — which is both a support
            // problem and a real one (the last writer wins on settings). macOS normally avoids it with the
            // fake-home farm in HeadlessUserDirSeeder; this is its genuine preparation-failure fallback. Say it
            // in the log AND in the panel, as a warning: co-op works, with a limitation the player should know
            // about before they report a bug.
            //
            // The shared godot.log is NO LONGER part of it: gameArgs above hands this seat its own --log-file,
            // so the host's log survives the spawn. The row still says the profile is shared, because that half
            // only applies while preparation has fallen back to the shared profile.
            Volatile.Write(ref _seatsShareTheHostProfile, 1);
            var platform = RuntimeInformation.OSDescription;
            HeadlessLog.Write(
                $"headless launching WITHOUT user-dir isolation slot={slot} platform={platform} — "
                + $"this seat shares the host's Godot user directory; its log goes to {seatLogPath ?? "the shared user directory"}.");
            CouchCoop.Mod.Connections.ConnectionRegistry.Shared.ReportHostIssue(
                SharedUserDirCode,
                "Players on this computer share one game profile.",
                "Co-op still works. Avoid changing game settings while other players are connected, and mention this line if you report a problem.",
                $"No per-slot Godot user directory is available on this platform ({platform}); seat slot {slot} was launched into the host's user directory."
                    + $" Its log is kept separate at: {seatLogPath ?? "unavailable — this seat shares the host's godot.log"}.",
                isWarning: true);
        }
        // Explicit paths, not user dirs: without isolation the seat's log is NOT `<userDir>/logs/godot.log`
        // (that one belongs to the host) but the per-slot file --log-file points at. Passing the user dir here
        // is what made every macOS seat failure report its client log as "unavailable".
        CaptureConnectionLogsLocked(
            slot,
            preparedUserDir?.HostUserDir is { } hostUserDir
                ? Path.Combine(hostUserDir, "logs", "godot.log")
                : Connections.ConnectionRegistry.HostLogPath,
            seatLogPath);
        // …and where that seat will write the port it binds, and the status record it falls back to when it
        // cannot reach the control channel. Same reasoning as the paths above (the user dir is known HERE and
        // nowhere later), and the fallback matters for the same reason: a seat launched without isolation writes
        // into the HOST's user dir, under its own slot-scoped names.
        CaptureSeatFilePathsLocked(
            slot,
            preparedUserDir?.SlotUserDir ?? HeadlessUserDirSeeder.ResolveHostUserDir());
        // SHARE THE HOST'S SECURE-ORIGIN CERTIFICATE CACHE. This must come AFTER the user-dir isolation above,
        // because that isolation is exactly what breaks the cache: the seeder repoints XDG_DATA_HOME (Linux) /
        // LOCALAPPDATA (Windows) at a per-slot directory, and the certificate cache defaults to
        // LocalApplicationData — so without this line every seat resolves a DIFFERENT, always-empty cache and
        // performs its own WAN fetch of the same published bundle.
        //
        // That costs one network round-trip per seat (up to the fetch timeout each) on a path where the seat's
        // secure port must be published quickly: a viewer's join waits on it and fails closed if it does not
        // arrive. Pointing every seat at the host's cache makes it a local file read instead — the host has
        // already fetched at startup, long before any seat is spawned.
        //
        // Writes can in principle interleave if two seats both find the cache stale at once; a torn bundle is
        // re-validated on load and simply misses, costing a re-fetch rather than a bad certificate.
        var secureCertCache = CouchCoop.Mod.Server.SecureOriginCertificates.DefaultCacheRoot();
        if (!string.IsNullOrWhiteSpace(secureCertCache))
        {
            psi.EnvironmentVariables[CouchCoop.Mod.Server.SecureOriginCertificates.CacheRootEnvironmentVariable] =
                secureCertCache;
        }

        // A seat receives only the protected leaf-bundle directory, never the signing identity.
        try
        {
            psi.EnvironmentVariables[CouchCoop.Mod.Server.DirectIpCertificates.SeatMaterialRootEnvironmentVariable] =
                CouchCoop.Mod.Server.DirectIpCertificates.DefaultSeatMaterialRoot();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            CouchCoopLog.Stderr("direct-ip-https seat storage unavailable: " + exception.GetType().Name);
        }

        // Prevent the headless child from inheriting the host's port so if it tried to spawn
        // sub-headless instances (it won't, but defensive) they'd start at the right base.
        psi.EnvironmentVariables.Remove("COUCHCOOP_HEADLESS_WRAPPER");
        // A seat never inherits the host's capture role or variables. Every configured seat gets its own standby table.
        StreamingSeatRole.ClearInheritedRole(psi);
        StreamingSeatLaunch.ClearInherited(psi);
        if (_streamingConfig is not null)
        {
            ApplyStreamingSeatLocked(slot, psi, preparedUserDir?.HostUserDir ?? HeadlessUserDirSeeder.ResolveHostUserDir());
        }
        MultiplayerNameStore.ConfigureSeatLaunch(psi, hasWrapper: _headlessWrapper is not null);

        ISeatStopEvent? stopEvent = null;
        try
        {
            stopEvent = SeatStopEvent.PrepareLaunch(psi, OperatingSystem.IsWindows(), Environment.ProcessId, slot,
                SeatStopEvent.Create);
            var proc = Process.Start(psi);
            if (proc != null)
            {
                _windowsSeatJob.Assign(() => proc.Handle);
                CouchCoopLog.Stderr($"headless spawned slot={slot} pid={proc.Id}");
                var owned = new OsHeadlessProcess(proc, stopEvent);
                stopEvent = null;
                return owned;
            }
            return null;
        }
        catch (Exception ex)
        {
            CouchCoopLog.Stderr($"headless launch failed slot={slot}: {ex.GetType().Name}: {ex.Message}");
            throw;
        }
        finally
        {
            stopEvent?.Dispose();
        }
    }

    internal static ProcessStartInfo HeadlessGameStartInfo(string gameExe, string gameArgs, string? wrapper = null)
    {
        if (wrapper is null)
            return new ProcessStartInfo { FileName = gameExe, Arguments = gameArgs, UseShellExecute = false };

        // Wrapper is e.g. "gamescope --backend headless -W 1280 -H 720 -w 1280 -h 720 -r 16 --"
        var spaceIdx = wrapper.IndexOf(' ');
        var wrapperExe = spaceIdx > 0 ? wrapper[..spaceIdx] : wrapper;
        var wrapperArgs = spaceIdx > 0 ? wrapper[(spaceIdx + 1)..] : string.Empty;
        return new ProcessStartInfo
        {
            FileName = wrapperExe,
            Arguments = $"{wrapperArgs} \"{gameExe}\" {gameArgs}",
            UseShellExecute = false,
        };
    }

    /// <summary>
    /// Load a standby capture on this launch: its private evidence directory (with any previous process's token and
    /// certificate hash removed, so a stale one can never be handed out), and <see cref="StreamingSeatLaunch.Environment"/>. Drops
    /// the role instead — the seat then launches as a normal one, and the viewer sees "not streaming" — when the
    /// hub's port is taken or the evidence directory cannot be prepared.
    /// </summary>
    internal void ApplyStreamingSeatLocked(int slot, ProcessStartInfo psi, string? hostUserDir)
    {
        var hubPort = HubPortForLaunch(slot);
        string? refusal = null;
        string? evidence = null;
        var config = _streamingConfig;
        if (config is null) refusal = "no capture is configured";
        else if (_captureLoadProbe.CaptureRefusal(config.Extension) is { } blocked) refusal = blocked;
        else if (hostUserDir is null) refusal = "the host user dir is unresolved";
        else if (SeatPortAvailability.TestBindRefusal(
                     hubPort, System.Net.IPAddress.Any) is { } bindError)
        {
            refusal = $"render-stream hub port {hubPort.ToString(CultureInfo.InvariantCulture)} is in use ({bindError})";
        }
        else
        {
            try
            {
                evidence = StreamingSeatLaunch.EvidenceDirectory(hostUserDir, slot);
                Directory.CreateDirectory(evidence);
                File.Delete(Path.Combine(evidence, StreamingSeatLaunch.TokenFileName));
                // And its WebTransport certificate hash: a stale one would pin a certificate this seat never serves.
                File.Delete(Path.Combine(evidence, StreamingSeatLaunch.CertificateHashFileName));
                if (Audio.Seat.GrcAudioCue.Requested(Environment.GetEnvironmentVariable(Audio.Seat.GrcAudioCue.EnvironmentVariable),
                        Environment.GetEnvironmentVariable("COUCHCOOP_AUDIO")))
                    File.Delete(Path.Combine(evidence, Audio.Seat.GrcAudioCue.TokenFileName));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                refusal = $"evidence dir unavailable ({exception.GetType().Name})";
            }
        }

        if (refusal is not null || evidence is null)
        {
            CouchCoopLog.Stderr($"streaming seat not launched slot={slot}: {refusal}; launching a normal seat");
            return;
        }

        if (config!.NetModule is { } netModule && _captureLoadProbe.LibraryRefusal(netModule) is { } netRefusal)
        {
            if (Interlocked.Exchange(ref _netModuleBlocked, 1) == 0)
                CouchCoopLog.Warn($"render-stream net module unavailable: {netRefusal}; using ws");
            config = config with { NetModule = null };
        }
        var hostPort = _controlPort?.Invoke() ?? 0;
        var origins = StreamingSeatLaunch.AllowedOrigins(
            hostPort, Environment.GetEnvironmentVariable(StreamingSeatLaunch.ExtraOriginsEnvironmentVariable));
        StreamingSeatLaunch.LanLaunch? lan = null;
        var lanTls = "none";
        if (Environment.GetEnvironmentVariable(Protocol.StreamingSeatDescriptor.DirectEnvironmentVariable) == "1")
            (lan, lanTls) = PrepareStreamingSeatLanLocked(evidence, hostPort, ref origins);
        var textures = new StreamingSeatLaunch.TextureLaunch(Server.CouchCoopCacheRoot.DefaultWritableTextureRoot,
            Environment.GetEnvironmentVariable(StreamingSeatLaunch.TextureDeliveryEnvironmentVariable),
            Environment.ProcessorCount, CountLiveSeatProcesses() + 1);
        var environment = StreamingSeatLaunch.Environment(config!, hubPort, evidence, origins, lan, hostPort,
            Audio.Host.GrcFmodModule.EnableForSeat(), textures);
        StreamingSeatLaunch.Apply(psi, environment);
        if (environment.TryGetValue("GRC_TEXTURE_DELIVERY", out var delivery))
        {
            CouchCoopLog.Stderr($"streaming seat textures slot={slot} delivery={delivery} "
                + $"encode_workers={environment.GetValueOrDefault("GRC_TEXTURE_ENCODE_WORKERS", "off")} "
                + $"processors={textures.ProcessorCount} seats={textures.SeatCount}");
        }
        CouchCoopLog.Stderr($"streaming seat launching slot={slot} hub={(lan is null ? "127.0.0.1" : "0.0.0.0")}:{hubPort.ToString(CultureInfo.InvariantCulture)} "
            + $"tls={lanTls} "
            + $"mode=standby root_size={StreamingSeatLaunch.RootSize(StreamingSeatLaunch.PresentationBaseWidth)} "
            + $"cap={config!.MaxPresentationWidth.ToString(CultureInfo.InvariantCulture)} "
            + $"carriers={(config.NetModule is null ? "ws" : "ws,wt")} "
            + $"origins={string.Join(',', origins)} evidence={evidence}");
    }

    private sealed record LanOfferCache(long At, StreamingSeatLan.Context Context);
    private LanOfferCache? _lanOffer;

    /// <summary>
    /// What a streaming seat launched now would offer the page at <paramref name="pageOrigin"/> WebTransport,
    /// wss with a host certificate that names that page's host, and plain ws, which the seat always serves to
    /// LAN pages (beside wss when the host has a certificate); null when no capture is configured. The host's
    /// certificates are re-read at most once a minute (it can prepare HTTPS while it runs). Plain values, not the DTO:
    /// the hot-reload assembly compiles its own copy of the browser DTOs.
    /// </summary>
    public (bool WebTransport, bool Tls, bool Ws)? RenderStreamLanOffer(string? pageOrigin)
    {
        if (_captureLoadProbe.BlockedReason is not null || _streamingConfig is not { } config) return null;
        var now = Environment.TickCount64;
        var cached = Volatile.Read(ref _lanOffer);
        if (cached is null || now - cached.At >= 60_000)
        {
            cached = new LanOfferCache(now, StreamingSeatLanContext?.Invoke() ?? StreamingSeatLan.Gather());
            Volatile.Write(ref _lanOffer, cached);
        }

        var host = Uri.TryCreate(pageOrigin, UriKind.Absolute, out var page) ? page.Host : null;
        return (config.NetModule is not null && Volatile.Read(ref _netModuleBlocked) == 0, host is not null && StreamingSeatLan.Covers(cached.Context.Tls, host), true);
    }

    /// <summary>The host's LAN context for a streaming launch (tests replace it); null means gather it from this machine.</summary>
    internal Func<StreamingSeatLan.Context>? StreamingSeatLanContext { get; set; }

    /// <summary>
    /// The hub port a streaming launch uses for a slot (tests replace it, so they never need the fixed band port that
    /// a running game may hold); null means <see cref="StreamingSeatLaunch.HubPortForSlot"/>.
    /// </summary>
    internal Func<int, int>? StreamingHubPortForSlot { get; set; }

    /// <summary>The hub port a streaming launch of <paramref name="slot"/> uses: the test override, else the slot's band port.</summary>
    internal int HubPortForLaunch(int slot) => StreamingHubPortForSlot?.Invoke(slot) ?? StreamingSeatLaunch.HubPortForSlot(slot);

    /// <summary>
    /// Stream the new renderer to the host's LAN pages (<see cref="StreamingSeatLan"/>): remove any pair a previous
    /// launch left, add the host's LAN page origins and write its certificate's PEM pair into the seat's private
    /// evidence directory. Returns the LAN launch and the certificate kind for the log; never the key.
    /// </summary>
    internal (StreamingSeatLaunch.LanLaunch Lan, string Tls) PrepareStreamingSeatLanLocked(
        string evidence, int hostPort, ref IReadOnlyList<string> origins)
    {
        try
        {
            StreamingSeatLan.DeletePair(evidence);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            CouchCoopLog.Stderr($"render-stream lan: stale certificate not removed ({exception.GetType().Name})");
        }

        var context = StreamingSeatLanContext?.Invoke() ?? StreamingSeatLan.Gather(CouchCoopLog.Stderr);
        var merged = new List<string>(origins);
        foreach (var origin in StreamingSeatLan.PageOrigins(context, hostPort))
        {
            if (!merged.Contains(origin, StringComparer.Ordinal)) merged.Add(origin);
        }

        origins = merged;
        if (context.Tls is not { } pair) return (new StreamingSeatLaunch.LanLaunch(), "none");
        try
        {
            var (certificate, key) = StreamingSeatLan.WritePair(evidence, pair);
            return (new StreamingSeatLaunch.LanLaunch(certificate, key), pair.Kind);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            CouchCoopLog.Stderr($"render-stream lan: certificate not written ({exception.GetType().Name}); serving without wss");
            return (new StreamingSeatLaunch.LanLaunch(), "none");
        }
    }

    /// <summary>
    /// Puts a seat's spirectl bridge Unix socket in an explicit directory, as <c>spirectl-bridge-slot-N.sock</c>.
    /// Unset by default, so each seat gets an instance-scoped name in <c>/tmp</c> (see
    /// <see cref="SpirectlBridgeEndpointEnvironment"/>). Setting it to <c>/tmp</c> restores the legacy shared path.
    /// Ignored on Windows, whose bridge is a named pipe.
    /// </summary>
    internal const string SeatBridgeSocketDirEnvironmentVariable = "COUCHCOOP_SEAT_BRIDGE_SOCKET_DIR";

    private const int MaxUnixSocketPathBytes = HeadlessUserDirSeeder.MaxUnixSocketPathBytes;

    /// <summary>
    /// The bridge endpoint a seat of <paramref name="slot"/> is launched with: a Unix socket, or a named pipe on
    /// Windows. The name carries an id derived from the HOST's own Godot user dir, so two hosts on one machine
    /// (an operator's game next to an isolated QA instance, say) never hand their slot-N seats the same endpoint.
    /// A bound socket is unlinked and rebound by whoever starts next, so a shared path does not fail loudly:
    /// it silently takes the other host's seat bridge.
    /// </summary>
    /// <remarks>
    /// The socket stays in <c>/tmp</c> rather than inside the slot's directory because a QA instance's user dir
    /// is already ~80 bytes deep, and a socket under it would not fit in <c>sun_path</c>. With no resolvable host
    /// user dir there is nothing to scope by, and the legacy per-slot names are kept.
    /// </remarks>
    internal static IReadOnlyDictionary<string, string?> SpirectlBridgeEndpointEnvironment(
        int slot,
        bool isWindows,
        string? hostUserDir,
        string? socketDirOverride = null)
    {
        var instance = SeatBridgeInstanceId(hostUserDir);
        var name = instance is null
            ? $"spirectl-bridge-slot-{slot}"
            : $"spirectl-bridge-{instance}-slot-{slot}";
        if (isWindows)
        {
            return new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["SPIRECTL_BRIDGE_SOCKET_PATH"] = null,
                ["SPIRECTL_BRIDGE_PIPE_NAME"] = name,
                ["SPIRECTL_BRIDGE_TCP_ADDRESS"] = null,
            };
        }

        var socketPath = $"/tmp/{name}.sock";
        if (!string.IsNullOrWhiteSpace(socketDirOverride))
        {
            var overridden = Path.Combine(socketDirOverride.Trim(), $"spirectl-bridge-slot-{slot}.sock");
            if (System.Text.Encoding.UTF8.GetByteCount(overridden) <= MaxUnixSocketPathBytes)
            {
                socketPath = overridden;
            }
            else
            {
                CouchCoopLog.Stderr(
                    $"headless bridge socket override ignored slot={slot}: {overridden} is longer than "
                    + $"{MaxUnixSocketPathBytes} bytes; using {socketPath}");
            }
        }

        return new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["SPIRECTL_BRIDGE_SOCKET_PATH"] = socketPath,
            ["SPIRECTL_BRIDGE_PIPE_NAME"] = null,
            ["SPIRECTL_BRIDGE_TCP_ADDRESS"] = null,
        };
    }

    /// <summary>
    /// The first 12 hex digits of SHA-256 over the host user dir, normalised (<c>./</c> segments and trailing
    /// separators removed), or null when there is none. <c>scripts/probe-five-player-run.mjs</c>
    /// <c>seatBridgeSocketFor</c> computes the same id from outside the game; both suites pin one vector.
    /// </summary>
    /// <remarks>Computed by <see cref="HeadlessUserDirSeeder.HostInstanceId"/>, which also scopes each seat's temp dir.</remarks>
    internal static string? SeatBridgeInstanceId(string? hostUserDir) => HeadlessUserDirSeeder.HostInstanceId(hostUserDir);

    /// <summary>
    /// <see cref="SeatReadyTimeoutEnvironmentVariable"/> resolved to a timeout: unset / blank / unparseable ⇒
    /// <see cref="DefaultSeatReadyTimeoutSeconds"/>; anything else ⇒ that many seconds, clamped into
    /// <see cref="MinSeatReadyTimeoutSeconds"/>..<see cref="MaxSeatReadyTimeoutSeconds"/>. Anything that does not
    /// parse as a plain number of seconds — <c>"sixty"</c>, but also <c>"60s"</c> — falls back to the default
    /// rather than being guessed at: honouring half of a malformed value would silently give the operator a
    /// deadline they did not ask for. Pure, so the band is testable without a game install.
    /// </summary>
    internal static TimeSpan ParseSeatReadyTimeout(string? raw)
        => ParseSeatTimeout(raw, DefaultSeatReadyTimeoutSeconds);

    /// <summary>
    /// <see cref="SeatContactTimeoutEnvironmentVariable"/> resolved to a timeout, on exactly the terms above:
    /// unset / blank / unparseable ⇒ <see cref="DefaultSeatContactTimeoutSeconds"/>, anything else clamped into
    /// the same band. One rule for both deadlines, so an operator who has learned one has learned the other.
    /// </summary>
    internal static TimeSpan ParseSeatContactTimeout(string? raw)
        => ParseSeatTimeout(raw, DefaultSeatContactTimeoutSeconds);

    private static TimeSpan ParseSeatTimeout(string? raw, double fallbackSeconds)
    {
        if (string.IsNullOrWhiteSpace(raw)
            || !double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || !double.IsFinite(seconds))
        {
            return TimeSpan.FromSeconds(fallbackSeconds);
        }

        return TimeSpan.FromSeconds(
            Math.Clamp(seconds, MinSeatReadyTimeoutSeconds, MaxSeatReadyTimeoutSeconds));
    }


    // Read per wait rather than cached: it costs one environment lookup per join, and a cached copy would be one
    // more thing to reason about on the hot-reload path for no gain.
    private static TimeSpan SeatReadyTimeout
        => ParseSeatReadyTimeout(Environment.GetEnvironmentVariable(SeatReadyTimeoutEnvironmentVariable));

    /// <inheritdoc cref="DefaultSeatContactTimeoutSeconds"/>
    private static TimeSpan SeatContactTimeout
        => ParseSeatContactTimeout(Environment.GetEnvironmentVariable(SeatContactTimeoutEnvironmentVariable));

    private async Task<int?> WaitForReadyAsync(int slot, Guid sessionId, CancellationToken ct)
    {
        var port = SlotToPort(slot);
        // The headless ENet-joins, preloads ~770 'Common' assets, builds the lobby scene, and only THEN starts its
        // browser HTTP server. Cold starts (first launch into a freshly isolated user dir, dummy-renderer texture
        // churn) routinely take 20-30s, and a low-power host (a Steam Deck's 15W, shared with the GPU, while it is
        // also running the host game) can run well past that while starting perfectly normally — so the deadline is
        // set against what the phone will wait for, not against a desktop stopwatch. See
        // DefaultSeatReadyTimeoutSeconds for the number, and SeatReadyTimeoutEnvironmentVariable to override it.
        var started = DateTimeOffset.UtcNow;
        var deadline = started + SeatReadyTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            lock (_lock)
            {
                // Process died or was released while we were waiting. NOTE: a same-name reconnect may
                // have transferred this slot to another session; only treat it as gone if the SLOT has
                // no live process — not if this specific session lost ownership (still a valid port).
                if (_disposed || !_processBySlot.TryGetValue(slot, out var proc)) return null;
                bool exited;
                int exitCode = 0;
                try { exited = proc.HasExited; if (exited) exitCode = proc.ExitCode; }
                catch { exited = true; }
                if (exited)
                {
                    CouchCoopLog.Stderr($"headless exited early slot={slot} exitCode={exitCode}");
                    RemoveNameForSlotLocked(slot);
                    ShutdownSlotLocked(slot, graceful: false);
                    _sessionToSlot.Remove(sessionId);
                    return null;
                }
            }
            if ((await _readinessProbe(port, ct).ConfigureAwait(false)).Responding)
            {
                CouchCoopLog.Stderr($"headless ready slot={slot} port={port}");
                return port;
            }

            await Task.Delay(250, ct).ConfigureAwait(false);
        }

        // Timeout: kill the process
        CouchCoopLog.Stderr($"headless startup timeout slot={slot} port={port} — killing.");
        lock (_lock)
        {
            _sessionToSlot.Remove(sessionId);
            RemoveNameForSlotLocked(slot);
            ShutdownSlotLocked(slot, graceful: false);
        }
        return null;
    }

    /// <summary>
    /// Ask a direct-port headless instance whether TLS is ready on its browser port, or
    /// <see langword="null"/> when it is not ready within <paramref name="timeout"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The instance owns certificate readiness. The host's certificate is not proof that a direct seat has
    /// enabled TLS yet, even though both protocols now use that seat's one browser port.
    /// </para>
    /// <para>
    /// The host explicitly requests TLS preparation before it starts this readiness check. The seat loads
    /// the host-shared cache and fetches only when the secure viewer's request has made that necessary.
    /// </para>
    /// <para>
    /// Only ever called for a TLS viewer. A plain-HTTP join never reaches here, which is what keeps that path
    /// byte-for-byte unchanged.
    /// </para>
    /// </remarks>
    public static async Task<int?> TryResolveSecurePortAsync(
        int httpPort,
        TimeSpan timeout,
        CancellationToken ct)
    {
        if (httpPort <= 0)
        {
            return null;
        }

        var deadline = DateTimeOffset.UtcNow + timeout;
        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(800) };

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                using var response = await http
                    .GetAsync($"http://127.0.0.1:{httpPort.ToString(CultureInfo.InvariantCulture)}{CouchCoop.Mod.Server.SecureOriginEndpoint.Route}", ct)
                    .ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    using var document = JsonDocument.Parse(body);
                    if (document.RootElement.TryGetProperty("securePort", out var value)
                        && value.ValueKind == JsonValueKind.Number
                        && value.TryGetInt32(out var securePort)
                        && securePort > 0)
                    {
                        return securePort;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Not up yet, or an older instance with no such route. Both are "keep waiting".
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return null;
            }

            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ask a headless seat, over loopback, to prepare its secure listener. This is called only for a TLS
    /// viewer; plain-HTTP joins never trigger certificate loading or provider traffic in the seat.
    /// </summary>
    public static async Task<bool> RequestSecureOriginAsync(int httpPort, CancellationToken ct)
    {
        if (httpPort <= 0)
        {
            return false;
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"http://127.0.0.1:{httpPort.ToString(CultureInfo.InvariantCulture)}{CouchCoop.Mod.Server.SecureOriginEndpoint.EnableRoute}")
            {
                Content = new ByteArrayContent([]),
            };
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Prepare an authorized leaf bundle once and await IP-specific readiness, without polling.</summary>
    public static Task<int?> RequestDirectIpOriginAsync(
        int httpPort, CouchCoop.Mod.Server.DirectIpSeatPreparation preparation, CancellationToken ct)
        => RequestDirectIpIdentityAsync(httpPort, preparation, refresh: false, ct);

    public static async Task<bool> RequestDirectIpRefreshAsync(
        int hostPort, CouchCoop.Mod.Server.DirectIpSeatPreparation preparation, CancellationToken ct)
        => preparation.HostPort == hostPort && hostPort > 0
            && await RequestDirectIpIdentityAsync(hostPort, preparation, refresh: true, ct).ConfigureAwait(false) == hostPort;

    private static async Task<int?> RequestDirectIpIdentityAsync(
        int httpPort, CouchCoop.Mod.Server.DirectIpSeatPreparation preparation, bool refresh, CancellationToken ct)
    {
        if (httpPort is <= 0 or > 65535 || !preparation.IsValid) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(12) };
            var query = $"?bundle={Uri.EscapeDataString(preparation.BundleId)}&address={Uri.EscapeDataString(preparation.Address)}&ca={Uri.EscapeDataString(preparation.CaFingerprint)}&hostPort={preparation.HostPort.ToString(CultureInfo.InvariantCulture)}";
            var route = refresh ? CouchCoop.Mod.Server.SecureOriginEndpoint.RefreshDirectIpRoute : CouchCoop.Mod.Server.SecureOriginEndpoint.EnableDirectIpRoute;
            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"http://127.0.0.1:{httpPort.ToString(CultureInfo.InvariantCulture)}{route}{query}")
            { Content = new ByteArrayContent([]) };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            // Never redirect on the strength of a generic TLS-ready flag or another authority's response.
            if (response.Content.Headers.ContentLength is > 4096) return null;
            await using var responseStream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var boundedBody = new MemoryStream();
            var buffer = new byte[4097];
            int count;
            while ((count = await responseStream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, 4097 - (int)boundedBody.Length)), token).ConfigureAwait(false)) > 0)
            {
                boundedBody.Write(buffer, 0, count);
                if (boundedBody.Length > 4096) return null;
            }
            var bytes = boundedBody.ToArray();
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            return root.TryGetProperty("securePort", out var port) && port.TryGetInt32(out var value)
                && value == httpPort
                && root.TryGetProperty("address", out var address) && address.GetString() == preparation.Address
                && root.TryGetProperty("caFingerprint", out var ca) && ca.GetString() == preparation.CaFingerprint
                ? value : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException
            || exception is OperationCanceledException && !ct.IsCancellationRequested) { return null; }
    }

    // Real readiness probe: any HTTP response (2xx/4xx/5xx) means the headless's browser server is
    // listening; only a connection-refused/timeout means it isn't up yet.
    internal static async Task<SeatListenerProbeResult> DefaultHttpReadinessAsync(int port, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(800) };
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var r = await http.GetAsync($"http://127.0.0.1:{port}/", ct).ConfigureAwait(false);
            return new SeatListenerProbeResult(true, null, SeatPortReachability.NotProbed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            // WHY it failed, not only that it did. "Not responding" on its own fitted three unrelated causes
            // (see SeatReadinessVerdict), and the difference between a REFUSED connection (nothing is listening
            // yet) and a DROPPED one (a local firewall rule ate the host's own loopback packet) is exactly the
            // evidence that tells two of them apart.
            var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var socketError = (exception as HttpRequestException)?.InnerException as System.Net.Sockets.SocketException;
            var cause = socketError is null
                ? exception.GetType().Name
                : $"{exception.GetType().Name}/{socketError.SocketErrorCode}";
            var failure = $"{cause} after {elapsed.ToString(CultureInfo.InvariantCulture)} ms";

            // …and then ONE raw TCP connect, on the failure path only, because the HTTP timeout alone still
            // fits two very different states. A DROPPED packet never completes the handshake. A listener that is
            // BOUND BUT WEDGED — accept loop stuck, HTTP server mid-init — completes it from the kernel backlog
            // and only the read times out. Both print the same TaskCanceledException, so without this the second
            // one would be reported as a firewall problem on a machine whose firewall is fine. A healthy join
            // never reaches here, and the connect carries the caller's token so a shutdown is not delayed.
            var reachability = ct.IsCancellationRequested
                ? new SeatPortProbe(SeatPortReachability.NotProbed, "not probed: the attempt was cancelled")
                // ClassificationProbeTimeout, NOT the survey's 250 ms: telling a refusal from a dropped packet
                // is the entire job here, and on Windows a refusal takes ~2 s to arrive (see that
                // constant). Under the shorter budget every Windows "nothing is listening" read as a dropped
                // packet and was reported to the operator as their firewall.
                : await SeatPortAvailability
                    .ProbeLoopbackAsync(port, SeatPortAvailability.ClassificationProbeTimeout, ct)
                    .ConfigureAwait(false);

            return new SeatListenerProbeResult(
                false, $"{failure}; {reachability.Detail}", reachability.Reachability);
        }
    }
}

/// <summary>
/// One result of the host's own loopback HTTP probe of a seat's assigned browser port, WITH the reason it
/// failed. The reason is the point: the probe used to return a bare bool, and the single word "not responding"
/// that produced was the whole evidence behind a message that fitted a port conflict, a local firewall rule and
/// a blocked phone equally well.
/// </summary>
/// <param name="Responding">Whether anything answered HTTP on the port. Any status code counts.</param>
/// <param name="Failure">Exception type (and socket error, where there is one) plus elapsed ms; null on success.</param>
/// <param name="Reachability">
/// What a raw TCP connect found immediately afterwards — measured only when the HTTP probe failed, and the fact
/// that separates "this machine is dropping its own packets" from "the listener is there and not serving yet".
/// <see cref="SeatPortReachability.NotProbed"/> whenever it was not measured, which must never be read as either.
/// </param>
internal readonly record struct SeatListenerProbeResult(
    bool Responding,
    string? Failure,
    SeatPortReachability Reachability);

/// <summary>
/// Real <see cref="IHeadlessProcess"/> over a spawned <see cref="Process"/>. Graceful stop sends SIGTERM
/// on Unix or signals a Windows streaming seat's event; both enter the seat's bounded exit sequence.
/// The hard <see cref="Kill"/> terminates the whole tree.
/// </summary>
internal sealed class OsHeadlessProcess(Process process, ISeatStopEvent? stopEvent = null)
    : IHeadlessProcess, IHeadlessProcessExitSignal, IDisposable
{
    private const int SIGTERM = 15;

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    public int Id => process.Id;
    public bool HasExited => process.HasExited;
    public int ExitCode => process.ExitCode;
    public Task WaitForExitAsync(CancellationToken cancellationToken)
        => process.WaitForExitAsync(cancellationToken);

    public bool RequestGracefulStop()
        => RequestGracefulStop(OperatingSystem.IsWindows(), OperatingSystem.IsLinux() || OperatingSystem.IsMacOS());

    internal bool RequestGracefulStop(bool isWindows, bool isUnix)
    {
        if (isWindows)
        {
            try { return stopEvent?.Set() ?? false; }
            catch { return false; }
        }
        // .NET's Process.Kill() always sends SIGKILL on Unix, which gives the headless no chance to
        // disconnect from ENet → the host keeps a stale peer (the phantom lobby player). Send SIGTERM
        // directly so the seat disarms capture and runs its bounded exit sequence instead.
        if (!isUnix)
        {
            return false; // non-Unix: no graceful signal available; caller falls back to Kill().
        }
        try
        {
            return kill(process.Id, SIGTERM) == 0;
        }
        catch
        {
            return false;
        }
    }

    public void KillForHostExit()
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
    }

    public void Kill()
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        // Process.Kill sends the signal asynchronously. Confirm its result before releasing the owned seat.
        process.WaitForExit(1000);
    }

    public void Dispose()
    {
        stopEvent?.Dispose();
        process.Dispose();
    }
}
