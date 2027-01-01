using System.IO;
using System.Runtime.InteropServices;

namespace CouchCoop.Mod.Session;

/// <summary>
/// Gives each headless seat its own Godot user directory for logs and writable settings.
/// Linux uses <c>XDG_DATA_HOME</c>, Windows uses <c>APPDATA</c>, and macOS uses a per-seat fake home.
/// </summary>
internal static partial class HeadlessUserDirSeeder
{
    // Share the game's regenerable, content-addressed caches to avoid rebuilding them for each seat.
    private static readonly string[] SharedCacheDirs = ["shader_cache", "vulkan"];

    // Keep mod data under couch-coop. Link only its cache leaf because the seat lives under
    // couch-coop itself and linking that ancestor would create a recursive directory cycle.
    internal const string CouchCoopDirName = "couch-coop";
    private static readonly string[] SharedCouchCoopCacheDirs = ["cache"];

    // Copy writable configuration on each spawn so the seat owns a fresh copy of the host's settings.
    // SeatCloudSaveIsolationPatch keeps these profiles off Steam Cloud.
    // HeadlessSeatModSelection applies the seat's mod choices after the copy.
    private static readonly string[] SeedCopyDirs = ["default", "ModConfig", "mod_configs", "steam"];

    /// <summary>
    /// Keep other mod data outside these trees so it stays out of seat copies and the save store.
    /// </summary>
    internal static IReadOnlyList<string> SeedCopyDirNames => SeedCopyDirs;

    // Exclude spirectl's backup copies from seed profiles to keep seat copies lean.
    private const string BackupMarker = ".spirectl-backup-";

    // The game quarantines unreadable saves as "<name>.VAL.corrupt"; never propagate that into a slot.
    private const string CorruptMarker = ".VAL.corrupt";

    // Seats receive the run from the host, so skip and prune local run saves and their derivatives.
    // Prefix matching includes backups and quarantines. SeatCloudSaveIsolationPatch prevents
    // Steam Cloud from fetching the omitted files at startup.
    private static readonly string[] RunSaveNamePrefixes = ["current_run.", "current_run_mp."];

    // Leave past runs out of seat profiles. Only the game's run history screen and its log exports read
    // them; unlocks and progression are in progress.save. They grow with every run the host finishes, and
    // each seat would hold another copy. HostProfileBackup keeps them for recovery.
    private static readonly string RunHistoryDirSuffix =
        Path.DirectorySeparatorChar + Path.Combine("saves", "history");

    private const string UserDataDirName = "SlayTheSpire2";

    /// <summary>The temp-dir variable .NET, Godot and native libraries all read on Linux and macOS.</summary>
    internal const string TempDirEnvironmentVariable = "TMPDIR";

    // Keep the seat temp directory name short to leave room for the .NET diagnostics socket,
    // especially under macOS's longer per-user temp path.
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
    /// Optional engine log sink shared with <c>HostProfileBackup</c> and injectable in game-free tests.
    /// </summary>
    internal static Action<string>? LogSink { get; set; }

    /// <summary>
    /// Writes to stderr and the log sink so seeding failures reach Steam players' game logs.
    /// </summary>
    internal static void Log(string message)
    {
        CouchCoopLog.Stderr(message);
        LogSink?.Invoke(message);
    }

    /// <summary>
    /// Re-seeds <c>user://</c> from the host on each spawn and returns the isolated environment.
    /// Returns null if isolation cannot be prepared so the caller can still launch the seat.
    /// </summary>
    /// <param name="hostChosenSeatModRows">The resolved mod rows the host disabled for its seats.</param>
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
    /// The duplicate CouchCoop source to disable so the seat loads the host's copy. Null skips source pinning.
    /// </param>
    /// <param name="hostChosenSeatModRows">
    /// Null skips applying host mod choices and omits the per-seat log line about those choices.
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
                // Report that the fallback launch shares the host profile so players can diagnose shared saves.
                Log($"headless user-dir seed skipped slot={slot} platform={platform} — this seat "
                    + "shares the host's user directory: one settings/save profile for every player on this "
                    + "computer.");
                return null;
            }

            var hostUserDir = policy.HostUserDir;
            // Keep seats under couch-coop/headless-slots so cache cleanup can distinguish them from caches.
            var slotBase = policy.SlotBase;
            var slotUserDir = policy.SlotUserDir;
            if (platform == HeadlessUserDirPlatform.MacOs)
            {
                PrepareMacOsFakeHomeFarm(policy);
            }
            Directory.CreateDirectory(slotUserDir);
            Directory.CreateDirectory(Path.Combine(slotUserDir, "logs"));

            // Validate the temp directory separately because its parent can be world-writable.
            // If refused, inherit the host's temp directory and keep the rest of the isolation.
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

            // Refresh the seed trees on every spawn to pick up the host's current settings.
            foreach (var name in SeedCopyDirs)
            {
                var src = Path.Combine(hostUserDir, name);
                if (Directory.Exists(src))
                {
                    CopySeedTree(src, Path.Combine(slotUserDir, name), slot);
                }
            }

            // Prune only the slot's seed trees. Copying leaves any run saves from earlier spawns in place.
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

            // Apply the seat's mod choices after copying so the host's settings cannot overwrite them.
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
            // Match Windows environment names case-insensitively when overriding inherited entries.
            // Isolate TEMP/TMP so mods can extract DLLs without hitting files locked by the host.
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

        // Isolate TMPDIR so a seat cannot truncate a library mapped by the host.
        // Browser and bridge sockets use explicit paths. Shared cache locks are independent of TMPDIR.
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
    /// Resolves the host's user directory without a seat. Callers report resolution failures in
    /// their own context because there is no slot to name.
    /// </summary>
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
