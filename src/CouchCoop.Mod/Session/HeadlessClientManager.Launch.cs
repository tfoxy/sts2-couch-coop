using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace CouchCoop.Mod.Session;

public sealed partial class HeadlessClientManager
{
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
}
