using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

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
internal static class HeadlessUserDirSeeder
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

    private static void LinkSeatCaches(int slot, string hostUserDir, string slotUserDir)
    {
        // Symlink shared caches best-effort (skip if the host dir is absent; replace a stale/broken link).
        // Windows often denies symlink creation without developer mode/admin; isolation still works without
        // the warm shared cache, just slower on a cold slot.
        foreach (var name in SharedCacheDirs)
        {
            var target = Path.Combine(hostUserDir, name);
            if (Directory.Exists(target))
            {
                TryLinkSharedCache(slot, Path.Combine(slotUserDir, name), target);
            }
        }

        // The mod's own caches: a REAL `couch-coop` dir in the slot holding one symlink per shared leaf (see
        // SharedCouchCoopCacheDirs for why the whole dir must not be linked). Host leaves are created if
        // absent so the link always resolves — they're inside the mod's own folder, which is the one place
        // the mod is allowed to create things.
        var slotCouchCoop = Path.Combine(slotUserDir, CouchCoopDirName);
        Directory.CreateDirectory(slotCouchCoop);
        foreach (var leaf in SharedCouchCoopCacheDirs)
        {
            var target = Path.Combine(hostUserDir, CouchCoopDirName, leaf);
            try
            {
                Directory.CreateDirectory(target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                CouchCoopLog.Stderr($"headless user-dir host cache dir skipped slot={slot} name={CouchCoopDirName}/{leaf}: {ex.GetType().Name}: {ex.Message}");
                continue;
            }
            TryLinkSharedCache(slot, Path.Combine(slotCouchCoop, leaf), target);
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

    /// <summary>
    /// <c>&lt;host temp dir&gt;/cc&lt;6 hex&gt;&lt;slot&gt;</c>: scoped by <see cref="HostInstanceId"/> so two hosts on one
    /// machine never share a seat's temp dir, and kept short for the diagnostics socket. Null with no rooted
    /// host temp dir.
    /// </summary>
    internal static string? SeatTempDir(string? hostTempPath, string hostUserDir, int slot)
    {
        if (string.IsNullOrWhiteSpace(hostTempPath) || !Path.IsPathRooted(hostTempPath)
            || HostInstanceId(hostUserDir) is not { } instance)
        {
            return null;
        }

        return Path.Combine(
            hostTempPath,
            SeatTempDirPrefix + instance[..SeatTempDirInstanceHexDigits] + slot.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// The first 12 hex digits of SHA-256 over the host user dir, normalised (<c>./</c> segments and trailing
    /// separators removed), or null when there is none. Names this host's per-seat endpoints: see
    /// <c>HeadlessClientManager.SeatBridgeInstanceId</c> and <see cref="SeatTempDir"/>.
    /// </summary>
    internal static string? HostInstanceId(string? hostUserDir)
    {
        if (string.IsNullOrWhiteSpace(hostUserDir)) return null;
        var normalized = Path.IsPathRooted(hostUserDir) ? Path.GetFullPath(hostUserDir) : hostUserDir;
        normalized = Path.TrimEndingDirectorySeparator(normalized);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(digest, 0, 6).ToLowerInvariant();
    }

    // Create, or re-accept, a seat's temp dir. It lives in a world-writable parent (/tmp on Linux), so anything
    // already at that name is trusted only if it is a real directory this user owns; it is then narrowed to
    // owner-only. Anything else — a symlink, a file, another user's directory, an error — refuses the override.
    private static bool TryPrepareSeatTempDir(
        int slot,
        string path,
        HeadlessUserDirPlatform platform,
        Func<string, UnixPathStatus> inspect)
    {
        string? refusal;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return false;
            }

            var status = inspect(path);
            if (!status.Exists)
            {
                Directory.CreateDirectory(path, OwnerOnlyDirectoryMode);
                status = inspect(path);
            }

            refusal = status switch
            {
                { Exists: false } => "it could not be created",
                { IsSymbolicLink: true } => "it is a symbolic link",
                { IsDirectory: false } => "it is not a directory",
                { OwnedByCurrentUser: false } => "it is owned by another user",
                _ => null,
            };
            if (refusal is null && (status.Mode & UnixPermissionMask) != (int)OwnerOnlyDirectoryMode)
            {
                File.SetUnixFileMode(path, OwnerOnlyDirectoryMode);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException
            or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            refusal = $"{ex.GetType().Name}: {ex.Message}";
        }

        if (refusal is not null)
        {
            Log($"headless seat temp dir refused slot={slot} path={path} — {refusal}; this seat keeps the "
                + "host's temp directory.");
            return false;
        }

        var diagnosticsSocketBytes = Encoding.UTF8.GetByteCount(path) + 1 + DiagnosticsSocketNameBytes(platform);
        if (diagnosticsSocketBytes > MaxUnixSocketPathBytes)
        {
            CouchCoopLog.Stderr($"headless seat temp dir slot={slot} path={path} leaves no room for the .NET "
                + $"diagnostics socket ({diagnosticsSocketBytes} > {MaxUnixSocketPathBytes} bytes); diagnostic "
                + "tools cannot attach to this seat.");
        }

        return true;
    }

    private const int UnixPermissionMask = 0x1FF; // 0777
    private const int UnixFileTypeMask = 0xF000; // S_IFMT
    private const int UnixDirectoryType = 0x4000; // S_IFDIR
    private const int UnixSymbolicLinkType = 0xA000; // S_IFLNK

    /// <summary>
    /// <c>lstat</c> of <paramref name="path"/>: never follows a final symlink. Through the runtime's own
    /// System.Native shim, whose status record has begun Flags, Mode, Uid since .NET Core 1.0, because the BCL
    /// exposes no file owner and the libc <c>stat</c> layout differs per OS and architecture.
    /// </summary>
    internal static UnixPathStatus InspectUnixPath(string path)
    {
        if (NativeLStat(path, out var status) != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno == 2) // ENOENT, the same value on Linux and macOS
            {
                return new UnixPathStatus(false, false, false, false, 0);
            }

            throw new IOException($"lstat failed for {path}: errno {errno}.");
        }

        var type = status.Mode & UnixFileTypeMask;
        return new UnixPathStatus(
            Exists: true,
            IsSymbolicLink: type == UnixSymbolicLinkType,
            IsDirectory: type == UnixDirectoryType,
            OwnedByCurrentUser: status.Uid == NativeGetEUid(),
            Mode: status.Mode);
    }

    // Only the leading fields are read; the record is far smaller than Size on every runtime.
    [StructLayout(LayoutKind.Explicit, Size = 512)]
    private struct NativeFileStatus
    {
        [FieldOffset(4)] public int Mode;
        [FieldOffset(8)] public uint Uid;
    }

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_LStat", SetLastError = true)]
    private static extern int NativeLStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out NativeFileStatus status);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_GetEUid")]
    private static extern uint NativeGetEUid();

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

    // Godot's only proven macOS user-dir lever is HOME. A slot's HOME is nested under the real user dir, so
    // copying it would be both slow and unsafe: link all unrelated top-level entries instead, retaining three
    // real levels that lead to this slot's own SlayTheSpire2 directory. This is deliberately non-recursive;
    // following a source directory link would let a user's home point the farm back at itself.
    private static void PrepareMacOsFakeHomeFarm(HeadlessUserDirPolicy policy)
    {
        var hostHome = policy.HostHome
            ?? throw new InvalidOperationException("macOS user-dir policy did not resolve HOME.");
        var slotHome = policy.SlotBase;
        var hostLibrary = Path.Combine(hostHome, "Library");
        var slotLibrary = Path.Combine(slotHome, "Library");
        var hostApplicationSupport = Path.Combine(hostLibrary, "Application Support");
        var slotApplicationSupport = Path.Combine(slotLibrary, "Application Support");

        MirrorFarmLayer(hostHome, slotHome, "Library");
        MirrorFarmLayer(hostLibrary, slotLibrary, "Application Support");
        MirrorFarmLayer(hostApplicationSupport, slotApplicationSupport, UserDataDirName);
        Directory.CreateDirectory(policy.SlotUserDir);
    }

    private static void MirrorFarmLayer(string sourceDirectory, string slotDirectory, string excludedName)
    {
        Directory.CreateDirectory(slotDirectory);
        if (!Directory.Exists(sourceDirectory))
        {
            return;
        }

        // Enumerate one level only. In particular, do not descend into a source directory symlink.
        foreach (var entry in new DirectoryInfo(sourceDirectory).EnumerateFileSystemInfos())
        {
            if (IsMacOsFakeHomeExclusion(entry.Name, excludedName))
            {
                continue;
            }

            EnsureFarmSymlink(
                Path.Combine(slotDirectory, entry.Name),
                entry.FullName,
                entry is DirectoryInfo);
        }
    }

    // Kept independently testable because the macOS runner uses a case-insensitive APFS volume: an end-to-end
    // `lIbRaRy` fixture aliases `Library` there, so it cannot prove the comparison mode by being absent.
    internal static bool IsMacOsFakeHomeExclusion(string entryName, string excludedName)
        => string.Equals(entryName, excludedName, StringComparison.OrdinalIgnoreCase);

    // Unlike EnsureSymlink (the cache's best-effort, directory-only behavior), the fake-home farm must link
    // both files and directories and must repair stale links. Real entries are slot-owned and therefore sacred.
    private static void EnsureFarmSymlink(string link, string target, bool targetIsDirectory)
    {
        var existingTarget = new FileInfo(link).LinkTarget ?? new DirectoryInfo(link).LinkTarget;
        if (existingTarget is not null)
        {
            if (string.Equals(existingTarget, target, StringComparison.Ordinal))
            {
                return;
            }

            // File.Delete unlinks both kinds on the platforms we support; the Directory.Delete fallback covers
            // a filesystem that insists on treating a directory link as a directory operation.
            try
            {
                File.Delete(link);
            }
            catch (IOException)
            {
                Directory.Delete(link);
            }
        }
        else if (Directory.Exists(link) || File.Exists(link))
        {
            return;
        }

        if (targetIsDirectory)
        {
            Directory.CreateSymbolicLink(link, target);
        }
        else
        {
            File.CreateSymbolicLink(link, target);
        }
    }

    private static void TryLinkSharedCache(int slot, string link, string target)
    {
        try
        {
            EnsureSymlink(link, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            CouchCoopLog.Stderr($"headless user-dir cache link skipped slot={slot} link={link}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void EnsureSymlink(string link, string target)
    {
        // LinkTarget is non-null exactly when `link` is itself a symlink (including a broken one, where
        // Exists is false), so check it before Exists.
        var info = new DirectoryInfo(link);
        if (info.LinkTarget is not null)
        {
            if (string.Equals(info.LinkTarget, target, StringComparison.Ordinal))
            {
                return; // already the correct link
            }
            Directory.Delete(link); // stale link → recreate below (unlinks; never recurses into the target)
        }
        else if (info.Exists)
        {
            return; // a real dir already seeded there — leave it untouched
        }
        else if (File.Exists(link))
        {
            File.Delete(link);
        }

        Directory.CreateSymbolicLink(link, target);
    }

    // Recursively copy the host's seed tree over the slot's, OVERWRITING so a newly spawned instance picks up the
    // host's current settings. Walks explicitly (rather than SearchOption.AllDirectories) so directory symlinks are
    // never descended into: recursive enumeration follows reparse points with no cycle detection, and the slot dirs
    // now live inside `couch-coop`, so a stray link back to a shared cache would otherwise be walked (and copied)
    // forever. Backup + quarantine cruft is skipped, and run history is copy-if-missing (see RunHistoryDirSegment).
    // Per-file failures are logged and skipped: a partial re-seed still beats launching with no isolation at all.
    private static void CopySeedTree(string src, string dst, int slot, string relativePath = "")
    {
        var inRunHistory = relativePath.Length > 0
            && (Path.DirectorySeparatorChar + relativePath + Path.DirectorySeparatorChar)
                .Contains(RunHistoryDirSegment, StringComparison.Ordinal);
        Directory.CreateDirectory(dst);
        foreach (var entry in new DirectoryInfo(src).EnumerateFileSystemInfos())
        {
            if (entry.LinkTarget is not null)
            {
                continue; // never follow (or reproduce) a link inside the seed tree
            }

            var destination = Path.Combine(dst, entry.Name);
            if (entry is DirectoryInfo childDir)
            {
                CopySeedTree(childDir.FullName, destination, slot, Path.Combine(relativePath, entry.Name));
                continue;
            }

            // A seat skips every quarantine, which HostProfileBackup deliberately does NOT — see
            // IsSpirectlBackupFile. Inheriting a quarantined save is how a slot grew one in the first place.
            if (IsSpirectlBackupFile(entry.Name)
                || entry.Name.EndsWith(CorruptMarker, StringComparison.Ordinal)
                || IsRunSaveFile(entry.Name))
            {
                continue;
            }

            if (inRunHistory && File.Exists(destination))
            {
                continue; // bulky, append-only, settings-free: seed once, never re-copy
            }

            try
            {
                File.Copy(entry.FullName, destination, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                CouchCoopLog.Stderr($"headless user-dir seed file skipped slot={slot} file={entry.FullName}: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="fileName"/> is one of spirectl's own backup copies (<see cref="BackupMarker"/>) —
    /// dead weight in a profile, and worth nothing to anybody: not to a seat, and not to
    /// <c>HostProfileBackup</c>, which is the reason this one rule of the three is named rather than inlined.
    /// </summary>
    /// <remarks>
    /// The QUARANTINE rule (<see cref="CorruptMarker"/>) is deliberately not paired with it here, because the
    /// two callers genuinely disagree about it: a seat must never inherit a quarantined save (that is how they
    /// appear in a slot at all), while the backup keeps one, because a quarantined file is still the player's
    /// save and <c>docs/save-recovery.md</c> tells them renaming it back is worth trying.
    /// </remarks>
    internal static bool IsSpirectlBackupFile(string fileName)
        => fileName.Contains(BackupMarker, StringComparison.Ordinal);

    /// <summary>
    /// Whether <paramref name="fileName"/> is part of an in-progress run save — the <c>.save</c>, its
    /// <c>.backup</c> sibling, or a quarantined derivative of either. See <see cref="RunSaveNamePrefixes"/>.
    /// </summary>
    internal static bool IsRunSaveFile(string fileName)
    {
        foreach (var prefix in RunSaveNamePrefixes)
        {
            if (fileName.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // Delete every run-save file under the slot's seed tree, returning how many went. Walks explicitly and skips
    // links for the same reason CopySeedTree does: recursive enumeration follows reparse points with no cycle
    // detection, and the slot dirs live inside `couch-coop` alongside the shared-cache links. Per-file failures
    // are logged and skipped — one file that could not be deleted is not a reason to abandon a launch.
    private static int PruneRunSaves(string dir, int slot)
    {
        var pruned = 0;
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            if (entry.LinkTarget is not null)
            {
                continue;
            }

            if (entry is DirectoryInfo childDir)
            {
                pruned += PruneRunSaves(childDir.FullName, slot);
                continue;
            }

            if (!IsRunSaveFile(entry.Name))
            {
                continue;
            }

            try
            {
                File.Delete(entry.FullName);
                pruned++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                CouchCoopLog.Stderr($"headless user-dir run save not pruned slot={slot} file={entry.FullName}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        return pruned;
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
