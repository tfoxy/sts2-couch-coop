using System.IO;
using System.Runtime.InteropServices;

namespace CouchCoop.Mod.Session;

/// <summary>
/// Prepares an ISOLATED Godot user directory for a headless instance so each one writes its own
/// <c>logs/godot.log</c>, settings, and caches instead of interleaving into the host's single user dir
/// (and racing to overwrite shared files). The game sets <c>use_custom_user_dir=true</c> /
/// <c>custom_user_dir_name="SlayTheSpire2"</c>. Godot resolves that directory from <c>XDG_DATA_HOME</c>
/// on Linux, <c>APPDATA</c> on Windows, and <c>$HOME/Library/Application Support</c> on macOS. The macOS
/// path uses a per-slot fake home: its three real ancestors retain the isolated user dir while every other
/// home entry links back to the real home. Mods load from the install <c>mods/</c> dir (NOT <c>user://</c>),
/// so isolating <c>user://</c> does not affect mod loading.
/// </summary>
internal static partial class HeadlessUserDirSeeder
{
    // Large, regenerable, content-addressed caches living at the TOP of the user dir: SHARED with the host via
    // symlink so a fresh slot doesn't pay a cold-start cache rebuild, and concurrent writes (sha256-named files)
    // don't collide. These are the GAME's caches, so they stay where the game puts them.
    private static readonly string[] SharedCacheDirs = ["shader_cache", "vulkan"];

    // Everything the MOD creates in the user dir lives under `user://couch-coop/` — including the per-slot
    // headless dirs (see SlotBase). The mod's own caches are shared with the host per LEAF, not by linking the
    // whole `couch-coop` dir: the slot dirs are themselves inside `couch-coop`, so a slot-level
    // `couch-coop -> <userdir>/couch-coop` link would point at its own ancestor and turn any recursive walk of
    // the user dir into an infinite descent (recursive enumeration follows directory symlinks and has no cycle
    // detection — dotnet/runtime#97123). Linking the leaf keeps the warm cache shared with the cycle gone.
    //
    // ONE leaf, because every cache now hangs under `couch-coop/cache/<branch>/` (CouchCoopCacheRoot) rather
    // than beside each other at the top. A slot resolves the same branch as the host — it is the same install —
    // so it lands in the same branch directory through the link and shares the host's warm cache.
    internal const string CouchCoopDirName = "couch-coop";
    private static readonly string[] SharedCouchCoopCacheDirs = ["cache"];

    // Mutable config + the Steam profile: COPIED (per-file) so the slot OWNS its own writable copy instead of
    // sharing the host's. Seeding `steam/` is REQUIRED: without an existing profile the game sees every profile
    // file "Local file exists: False", kicks off a Steam cloud sync, and opens a modal — which blocks the
    // headless's CouchCoop browser server from ever starting (the readiness probe then times out). With the
    // profile seeded there's no sync and the browser server comes up in ~4s. The game uses the `steam/<id>/`
    // profile path (not `default/`), but we seed both cheaply.
    //
    // Patches.SeatCloudSaveIsolationPatch now removes a seat's cloud sync entirely, so that startup stall can no
    // longer be provoked at all — but seeding stays REQUIRED for the settings below, which no patch supplies.
    //
    // The copy OVERWRITES: Prepare() runs only from HeadlessClientManager.LaunchReal, i.e. only when a NEW
    // instance is about to be spawned (a reused live instance never re-enters this path), so every spawn must
    // inherit the host's CURRENT settings. Language and fps live in steam/<id>/settings.save; fast-mode lives in
    // steam/<id>/[modded/]profile<N>/saves/prefs.save — the `steam` tree covers all of them. Copy-if-missing
    // (the previous behavior) froze a slot at whatever it was first seeded with, which is how slots ended up on
    // language "esp" and fps 24 while the host was on "eng"/60.
    //
    // WHAT THE COPY DOES NOT CARRY, and it is a settings value living in this very file: the per-mod enable
    // flags (`mod_settings.mod_list`, one row per (mod id, source) pair in steam/<id>/settings.save). Those the
    // host REWRITES from the mods it found, after it has already decided which ones to load — so the copy is a
    // record of what the host discovered, not of what it chose. The seat's CouchCoop row is therefore pinned
    // explicitly after the copy, along with any mod the host switched off for its seats; see
    // HeadlessSeatModSelection.
    private static readonly string[] SeedCopyDirs = ["default", "mod_configs", "steam"];

    /// <summary>
    /// The seed dir names, exposed because ANYTHING ELSE THIS MOD WRITES INTO THE USER DIR MUST STAY OUT OF
    /// THEM: a directory inside one is copied into every seat on every spawn, and — for the trees the game's own
    /// save store owns — is then something the store and its cloud sync can see. <c>HostProfileBackup</c>
    /// is the current reason this is readable, and the suite asserts the separation rather than trusting it.
    /// </summary>
    internal static IReadOnlyList<string> SeedCopyDirNames => SeedCopyDirs;

    // spirectl leaves many "settings.save.spirectl-backup-<ts>" files in steam/<id>/; they're pure cruft for a
    // fresh slot (≈half the dir) — skip them so each slot copies only the real profile (~real files, not backups).
    private const string BackupMarker = ".spirectl-backup-";

    // The game quarantines unreadable saves as "<name>.VAL.corrupt"; never propagate that into a slot.
    private const string CorruptMarker = ".VAL.corrupt";

    // IN-PROGRESS RUN SAVES ARE NEVER SEEDED, and are PRUNED from a slot that already has them.
    //
    // A run save is the one file in the profile that is not configuration: it is the state of a game somebody is
    // in the middle of playing, and it is bound to the players it was created for. Copying the host's live copy
    // into a slot hands a seat a save it is not a participant in; the seat's own main menu then validates it,
    // rejects it, and quarantines it as "<name>.<ts>.VAL.corrupt" — a file the player later finds in their
    // profile. Nothing a seat does needs one: a seat is a CLIENT that receives the run over the network from the
    // host, and it never starts one from disk.
    //
    // The PRUNE is the half that actually clears the field. CopySeedTree only adds and overwrites, so a run save
    // a previous spawn already copied would otherwise survive every future spawn untouched, however carefully the
    // copy skipped it.
    //
    // Matched by name prefix rather than exact name so the whole family goes: the ".save" itself, its ".backup"
    // sibling, and any ".<ts>.VAL.corrupt" / ".<ts>.FUT.corrupt" quarantine the seat made out of one.
    //
    // WHY THIS IS SAFE ONLY ALONGSIDE Patches.SeatCloudSaveIsolationPatch. A seat whose save store still mirrors
    // to Steam Cloud reconciles the profile against the cloud at startup, and a file it has NO local copy of is
    // the expensive case: one remote round trip per missing path, with the rest of startup waiting on it. Leaving
    // run saves out would have swapped a corrupted profile for the startup stall this seeder exists to avoid.
    // The patch skips the seat's cloud sync outright, so there is no round trip to provoke and the omission is
    // free. Do not relax that patch without revisiting this list.
    private static readonly string[] RunSaveNamePrefixes = ["current_run.", "current_run_mp."];

    // Past-run history (steam/<id>/profile<N>/saves/history/) is ~2/3 of the profile bytes, is append-only, and
    // carries no settings — so it is seeded copy-if-missing instead of being re-copied on every spawn. It is
    // still seeded (rather than skipped outright) so the slot's profile stays complete and the game has no reason
    // to start a Steam cloud sync for missing files.
    private static readonly string RunHistoryDirSegment =
        Path.DirectorySeparatorChar + Path.Combine("saves", "history") + Path.DirectorySeparatorChar;

    private const string UserDataDirName = "SlayTheSpire2";

    /// <summary>The temp-dir variable .NET, Godot and native libraries all read on Linux and macOS.</summary>
    internal const string TempDirEnvironmentVariable = "TMPDIR";

    // A seat's private temp dir is "<host temp dir>/cc<6 hex><slot>": deliberately SHORT. The .NET runtime binds
    // its diagnostics socket in the temp dir (see DiagnosticsSocketNameBytes), and macOS's per-user temp dir
    // is already ~49 bytes deep, so a slot-dir-style name would push that socket past sun_path.
    private const string SeatTempDirPrefix = "cc";
    private const int SeatTempDirInstanceHexDigits = 6;

    /// <summary>
    /// The longest Unix socket path this mod hands out or creates: <c>sockaddr_un.sun_path</c> is 104 bytes on
    /// macOS and 108 on Linux, NUL included. Keep the smaller one.
    /// </summary>
    internal const int MaxUnixSocketPathBytes = 103;

    /// <summary>
    /// Bytes of the longest name the .NET runtime gives its diagnostics IPC socket inside the temp dir:
    /// <c>dotnet-diagnostic-{pid}-{start key}-socket</c> with a 7-digit Linux pid (5 on macOS) and a 10-digit
    /// start key. Only <c>dotnet-trace</c>/<c>dotnet-counters</c>/<c>dotnet-dump collect</c> attach through it;
    /// a runtime that cannot bind it starts normally.
    /// </summary>
    internal static int DiagnosticsSocketNameBytes(HeadlessUserDirPlatform platform)
        => "dotnet-diagnostic-".Length + (platform == HeadlessUserDirPlatform.MacOs ? 5 : 7) + "-".Length + 10
            + "-socket".Length;

    private const UnixFileMode OwnerOnlyDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// An extra sink for the lines this type — and <c>HostProfileBackup</c>, which narrates through the
    /// same <see cref="Log"/> — emit. <c>CouchCoopMod.Init</c> points it at
    /// <c>CouchCoopLog.Error</c>, which is the only channel that reaches <c>godot.log</c> in the shipped Steam
    /// flow — and, keeping only ERROR entries, the connections report's log excerpt.
    /// </summary>
    /// <remarks>
    /// A hook rather than a direct <c>CouchCoopLog</c> call, for the reason
    /// <see cref="Server.CouchCoopCacheRoot.LogSink"/> gives and one more: this type IS reachable from the
    /// suite, which runs with no Godot engine, and the game's logger is not safe to call from there.
    /// The suite uses the same hook to read the lines back.
    /// </remarks>
    internal static Action<string>? LogSink { get; set; }

    /// <summary>
    /// Both channels, for the reason this round exists: <c>Console.Error</c> is discarded by a Steam-launched
    /// game, so a line that goes only there cannot be read by the player who hit the problem.
    /// </summary>
    internal static void Log(string message)
    {
        CouchCoopLog.Stderr(message);
        LogSink?.Invoke(message);
    }

    /// <summary>
    /// Returns the child environment needed to isolate <c>user://</c> for <paramref name="slot"/>, re-seeding it
    /// from the host's user dir. Called once per SPAWN (never for a reused live instance), so the settings the
    /// host currently has — language, fps, fast mode — are what the new instance starts with.
    /// Best-effort: returns null if the slot dir can't be prepared (the caller then launches without isolation).
    /// </summary>
    /// <param name="hostChosenSeatModRows">
    /// The mod-list rows the host switched off for its seats, already resolved and cascaded. Handed in as data
    /// rather than read here, because this file is source-linked into the game-free macOS suite and the
    /// inventory behind them is not. Empty means none — and is still worth passing, because it is what makes
    /// the seat's "which mods were disabled" line say so affirmatively.
    /// </param>
    public static HeadlessUserDirPrepareResult? Prepare(int slot, IReadOnlyCollection<SeatModRowKey> hostChosenSeatModRows)
        => Prepare(
            slot,
            CurrentPlatform(),
            Environment.GetEnvironmentVariable,
            Environment.GetFolderPath,
            HeadlessSeatModSelection.SourceToDisableForThisHost(),
            hostChosenSeatModRows,
            Path.GetTempPath());

    internal static HeadlessUserDirPrepareResult? PrepareForTextureJob(
        string profileBase, IReadOnlyCollection<SeatModRowKey> disabledRows)
        => Prepare(0, CurrentPlatform(), Environment.GetEnvironmentVariable, Environment.GetFolderPath,
            HeadlessSeatModSelection.SourceToDisableForThisHost(), disabledRows, isolatedBase: profileBase);

    /// <param name="seatModSourceToDisable">
    /// The <c>couchcoop</c> mod-list row source the seeded profiles must disable, so the seat loads the same copy
    /// of the mod as this host. <see langword="null"/> leaves that row exactly as copied — which is what the
    /// pure seeding tests want, and what a host that cannot tell where its own CouchCoop came from must do
    /// rather than guess.
    /// </param>
    /// <param name="hostChosenSeatModRows">
    /// See the public overload. <see langword="null"/> (the pure seeding tests) applies no host choice and
    /// writes no per-seat line.
    /// </param>
    /// <param name="hostTempPath">See <see cref="ResolvePolicy"/>.</param>
    /// <param name="inspectTempDir">
    /// How the seat temp dir is examined (no-follow) before it is trusted. Null means the real filesystem;
    /// the suite injects one to stand in for a directory another user owns, which it cannot create.
    /// </param>
    internal static HeadlessUserDirPrepareResult? Prepare(
        int slot,
        HeadlessUserDirPlatform platform,
        Func<string, string?> getEnvironmentVariable,
        Func<Environment.SpecialFolder, string> getFolderPath,
        string? seatModSourceToDisable = null,
        IReadOnlyCollection<SeatModRowKey>? hostChosenSeatModRows = null,
        string? hostTempPath = null,
        Func<string, UnixPathStatus>? inspectTempDir = null,
        string? isolatedBase = null)
    {
        try
        {
            var policy = ResolvePolicy(slot, platform, getEnvironmentVariable, getFolderPath, hostTempPath, isolatedBase);
            if (policy is null)
            {
                // Was silent, and it is the one return in this file a player can be affected by without any
                // trace: the caller launches the seat anyway, into the HOST's user dir. Say what that costs.
                // The log half of this used to be named here too. It is no longer true: the LAUNCHER hands a
                // seat with no isolation its own --log-file, so the host's godot.log survives the spawn. What
                // remains unisolated — and unfixable without a per-slot user dir — is the profile.
                Log($"headless user-dir seed skipped slot={slot} platform={platform} — this seat "
                    + "shares the host's user directory: one settings/save profile for every player on this "
                    + "computer.");
                return null;
            }

            var hostUserDir = policy.HostUserDir;
            // Keep per-slot dirs together under the mod's own folder (user://couch-coop/headless-slots/slot-N) so
            // NOTHING the mod creates in the user profile sits outside `couch-coop`. They stay nested one level
            // under `headless-slots` rather than directly under `couch-coop` so a future cache sweeper can never
            // mistake a slot for a cache namespace. The platform data-root env points at the slot base; user://
            // nests SlayTheSpire2 underneath it.
            var slotBase = policy.SlotBase;
            var slotUserDir = policy.SlotUserDir;
            if (platform == HeadlessUserDirPlatform.MacOs)
            {
                PrepareMacOsFakeHomeFarm(policy);
            }
            Directory.CreateDirectory(slotUserDir);
            Directory.CreateDirectory(Path.Combine(slotUserDir, "logs"));

            // The seat temp dir has its own creation path: it sits in a directory every user can write to, so
            // it is trusted only as a real, owner-only directory of ours. Refused, the seat keeps the host's
            // temp dir — the behaviour before it had one — rather than losing the rest of its isolation.
            var childEnvironment = policy.EnvironmentVariables;
            if (policy.SeatTempDir is { } seatTempDir
                && !TryPrepareSeatTempDir(slot, seatTempDir, platform, inspectTempDir ?? InspectUnixPath))
            {
                childEnvironment = policy.EnvironmentVariables
                    .Where(pair => !string.Equals(pair.Key, TempDirEnvironmentVariable, StringComparison.Ordinal))
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            }

            foreach (var (name, dir) in policy.EnvironmentVariables)
            {
                if (policy.SeatTempDir is not null
                    && string.Equals(name, TempDirEnvironmentVariable, StringComparison.Ordinal))
                {
                    continue;
                }

                Directory.CreateDirectory(dir);
            }

            if (isolatedBase is null)
            {
                LinkSeatCaches(slot, hostUserDir, slotUserDir);
            }

            // Re-seed config + the Steam profile from the host on EVERY spawn (per-file overwrite) so a new
            // instance always runs the host's current language / fps / fast-mode. Only the seed dirs are touched:
            // `logs/` (the whole reason per-slot dirs exist), the shared-cache links, and anything else the slot
            // owns are left alone. Backup and quarantine cruft is skipped; run history is copy-if-missing.
            foreach (var name in SeedCopyDirs)
            {
                var src = Path.Combine(hostUserDir, name);
                if (Directory.Exists(src))
                {
                    CopySeedTree(src, Path.Combine(slotUserDir, name), slot);
                }
            }

            // AFTER the copy, over the slot's OWN tree: drop any in-progress run save a previous spawn left
            // behind. The copy above cannot do this — it only ever adds and overwrites, so a file it now skips
            // stays exactly where an older build of this seeder put it. See RunSaveNamePrefixes.
            var pruned = 0;
            foreach (var name in SeedCopyDirs)
            {
                var dir = Path.Combine(slotUserDir, name);
                if (Directory.Exists(dir))
                {
                    pruned += PruneRunSaves(dir, slot);
                }
            }

            if (pruned > 0)
            {
                CouchCoopLog.Stderr(
                    $"headless user-dir run saves pruned slot={slot} count={pruned} — a seat "
                    + "receives the run from the host over the network and never loads one from disk.");
            }

            // AFTER the copy, and only over the copy: the seat's own settings.save now says which copy of
            // CouchCoop it may load, instead of inheriting a mod list the host rewrote from discovery — and which
            // mods the host switched off for its seats.
            if (seatModSourceToDisable is not null || hostChosenSeatModRows is not null)
            {
                var outcome = HeadlessSeatModSelection.ApplyToSeat(
                    slotUserDir, seatModSourceToDisable, hostChosenSeatModRows, slot);
                if (isolatedBase is not null && hostChosenSeatModRows is { Count: > 0 } && outcome.FellShort)
                {
                    Log("texture prepare profile could not apply the seat mod selection");
                    return null;
                }
            }

            return new HeadlessUserDirPrepareResult(slotBase, slotUserDir, childEnvironment, hostUserDir);
        }
        catch (Exception ex)
        {
            Log($"headless user-dir seed failed slot={slot}: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static HeadlessUserDirPlatform CurrentPlatform()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return HeadlessUserDirPlatform.Linux;
        }
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return HeadlessUserDirPlatform.Windows;
        }
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return HeadlessUserDirPlatform.MacOs;
        }
        return HeadlessUserDirPlatform.Unsupported;
    }

    /// <param name="hostTempPath">
    /// The HOST's temp dir (<see cref="Path.GetTempPath"/>), under which a Linux or macOS seat gets its own.
    /// <see langword="null"/> leaves the seat on the host's temp dir; the pure seeding tests that do not care
    /// pass nothing, so they never create anything outside their own fixture.
    /// </param>
    internal static HeadlessUserDirPolicy? ResolvePolicy(
        int slot,
        HeadlessUserDirPlatform platform,
        Func<string, string?> getEnvironmentVariable,
        Func<Environment.SpecialFolder, string> getFolderPath,
        string? hostTempPath = null,
        string? isolatedBase = null)
    {
        // The data root does not depend on the slot — see ResolveDataRoot, which is also how a caller with no
        // slot at all reaches the HOST's user dir. Only the per-slot names below do.
        if (ResolveDataRoot(platform, getEnvironmentVariable, getFolderPath, $"slot={slot} platform={platform}")
            is not { } dataRoot)
        {
            return null;
        }

        var (dataHome, hostHome) = dataRoot;

        var resolvedSlotBase = isolatedBase ?? SlotBase(Path.Combine(dataHome, UserDataDirName), slot);
        var environment = platform switch
        {
            HeadlessUserDirPlatform.Linux => new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["XDG_DATA_HOME"] = resolvedSlotBase,
            },
            // OrdinalIgnoreCase because Windows environment names are case-insensitive and the launch path
            // merges these into a dictionary that already holds the parent process's own spelling of them.
            //
            // TEMP/TMP too: a mod that unpacks a DLL to a fixed path under the temp dir and then loads it finds
            // that file locked by the HOST, which loaded the same path first. Windows refuses the overwrite, the
            // mod fails to initialise in the seat only, and the seat then carries different game content than
            // the host, so the game's own handshake refuses its join. Nothing of ours needs the seat's temp dir
            // to match the host's: named pipes are kernel objects on Windows, not files under it.
            HeadlessUserDirPlatform.Windows => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["APPDATA"] = resolvedSlotBase,
                ["LOCALAPPDATA"] = Path.Combine(resolvedSlotBase, "LocalAppData"),
                ["TEMP"] = Path.Combine(resolvedSlotBase, "Temp"),
                ["TMP"] = Path.Combine(resolvedSlotBase, "Temp"),
            },
            HeadlessUserDirPlatform.MacOs => new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["HOME"] = resolvedSlotBase,
            },
            // Unreachable: ResolveDataRoot has already refused every platform without a data-root variable.
            _ => throw new InvalidOperationException($"No per-slot environment is known for {platform}."),
        };

        var hostUserDir = Path.Combine(dataHome, UserDataDirName);
        var slotUserDir = platform == HeadlessUserDirPlatform.MacOs
            ? Path.Combine(resolvedSlotBase, "Library", "Application Support", UserDataDirName)
            : Path.Combine(resolvedSlotBase, UserDataDirName);

        // TMPDIR on Linux and macOS, for the reason TEMP/TMP is set on Windows above. The failure differs but is
        // no better: an overwrite there is not refused, it truncates a file the host has mapped, and the host
        // crashes the next time it touches the part of that library it has not read yet. Two of our own
        // host<->seat rendezvous used to live in the temp dir: the seat browser pipe now travels as an absolute
        // path in the host's temp dir (SeatBrowserPipe.EndpointFor), and the spirectl bridge socket is an
        // explicit path (SpirectlBridgeEndpointEnvironment). The runtime's named-mutex files sit under /tmp
        // whatever TMPDIR says, so the cache gates the host and its seats share still meet.
        string? seatTempDir = null;
        if (platform is HeadlessUserDirPlatform.Linux or HeadlessUserDirPlatform.MacOs)
        {
            if (isolatedBase is not null)
            {
                environment[TempDirEnvironmentVariable] = Path.Combine(Path.GetDirectoryName(isolatedBase)!, "temp");
            }
            else if (SeatTempDir(hostTempPath, hostUserDir, slot) is { } resolvedSeatTempDir)
            {
                seatTempDir = resolvedSeatTempDir;
                environment[TempDirEnvironmentVariable] = seatTempDir;
            }
        }

        return new HeadlessUserDirPolicy(hostUserDir, resolvedSlotBase, slotUserDir, environment, hostHome, seatTempDir);
    }

    private const int UnixPermissionMask = 0x1FF; // 0777
    private const int UnixFileTypeMask = 0xF000; // S_IFMT
    private const int UnixDirectoryType = 0x4000; // S_IFDIR
    private const int UnixSymbolicLinkType = 0xA000; // S_IFLNK

    /// <summary>
    /// WHERE THE GAME'S OWN USER DIRECTORY IS ON THIS MACHINE — the host's, with no slot involved.
    /// </summary>
    /// <remarks>
    /// Exists for <c>HostProfileBackup</c>, which needs the host's profile path BEFORE a slot has been chosen
    /// (and off the manager's lock). It shares <see cref="ResolveDataRoot"/> with <see cref="ResolvePolicy"/>
    /// rather than repeating the platform switch, because a second copy of that switch is a second thing to get
    /// wrong on the two platforms nobody here can run. Deliberately SILENT: the one line a failure to resolve
    /// deserves is the caller's, and a "slot=… isolation unavailable" line from a path that has no slot would
    /// read as a seat problem.
    /// </remarks>
    internal static string? ResolveHostUserDir()
        => ResolveHostUserDir(CurrentPlatform(), Environment.GetEnvironmentVariable, Environment.GetFolderPath);

    internal static string? ResolveHostUserDir(
        HeadlessUserDirPlatform platform,
        Func<string, string?> getEnvironmentVariable,
        Func<Environment.SpecialFolder, string> getFolderPath)
        => ResolveDataRoot(platform, getEnvironmentVariable, getFolderPath, logContext: null) is { } dataRoot
            ? Path.Combine(dataRoot.DataHome, UserDataDirName)
            : null;

    /// <summary>
    /// The platform's data root — the directory the game's <c>SlayTheSpire2</c> user dir sits in — plus the real
    /// <c>HOME</c> on macOS, which the fake-home farm needs. Null when this platform has no data-root lever.
    /// </summary>
    /// <param name="logContext">
    /// What to name in a refusal line (<c>slot=N platform=P</c>), or <see langword="null"/> to refuse silently
    /// for a caller that has no slot to name and narrates its own failure.
    /// </param>
    private static (string DataHome, string? HostHome)? ResolveDataRoot(
        HeadlessUserDirPlatform platform,
        Func<string, string?> getEnvironmentVariable,
        Func<Environment.SpecialFolder, string> getFolderPath,
        string? logContext)
    {
        string dataHome;
        string? hostHome = null;
        switch (platform)
        {
            case HeadlessUserDirPlatform.Linux:
                var xdg = getEnvironmentVariable("XDG_DATA_HOME");
                dataHome = string.IsNullOrWhiteSpace(xdg)
                    ? Path.Combine(getFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share")
                    : xdg;
                break;

            case HeadlessUserDirPlatform.Windows:
                var appData = getEnvironmentVariable("APPDATA");
                dataHome = string.IsNullOrWhiteSpace(appData)
                    ? getFolderPath(Environment.SpecialFolder.ApplicationData)
                    : appData;
                break;

            case HeadlessUserDirPlatform.MacOs:
                hostHome = getEnvironmentVariable("HOME");
                if (string.IsNullOrWhiteSpace(hostHome))
                {
                    LogUnavailable(logContext, "HOME resolved empty.");
                    return null;
                }

                dataHome = Path.Combine(hostHome, "Library", "Application Support");
                break;

            default:
                LogUnavailable(
                    logContext,
                    "no per-slot data-root environment variable is known for this platform.");
                return null;
        }

        if (string.IsNullOrWhiteSpace(dataHome))
        {
            LogUnavailable(logContext, "this platform's data-root path resolved empty.");
            return null;
        }

        return (dataHome, hostHome);
    }

    private static void LogUnavailable(string? logContext, string reason)
    {
        if (logContext is null)
        {
            return;
        }

        Log($"headless user-dir isolation unavailable {logContext} — {reason}");
    }

    private static string SlotBase(string hostUserDir, int slot)
    {
        return Path.Combine(hostUserDir, CouchCoopDirName, "headless-slots", $"slot-{slot}");
    }
}

internal enum HeadlessUserDirPlatform
{
    Unsupported,
    Linux,
    Windows,

    /// <summary>Uses <c>HOME</c> plus a fake-home farm because macOS has no data-root variable.</summary>
    MacOs,
}

internal sealed record HeadlessUserDirPrepareResult(
    string SlotBase,
    string SlotUserDir,
    IReadOnlyDictionary<string, string> EnvironmentVariables,
    string? HostUserDir = null);

internal sealed record HeadlessUserDirPolicy(
    string HostUserDir,
    string SlotBase,
    string SlotUserDir,
    IReadOnlyDictionary<string, string> EnvironmentVariables,
    string? HostHome = null,
    string? SeatTempDir = null);

/// <summary>What a no-follow look at a path found. <see cref="Mode"/> is the raw <c>st_mode</c>.</summary>
internal readonly record struct UnixPathStatus(
    bool Exists,
    bool IsSymbolicLink,
    bool IsDirectory,
    bool OwnedByCurrentUser,
    int Mode);
