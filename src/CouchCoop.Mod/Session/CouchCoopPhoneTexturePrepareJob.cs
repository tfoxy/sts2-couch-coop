using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Diagnostics;

namespace CouchCoop.Mod.Session;

internal sealed record CouchCoopPhoneTexturePrepareRequest(
    string CacheDirectory, string VersionName, string ModsetHash, IReadOnlyList<SeatModRowKey> DisabledRows)
{
    internal string ManifestPath => CouchCoopPhoneTextureManifest.PathFor(CacheDirectory, VersionName, ModsetHash);
}

internal sealed class CouchCoopPhoneTexturePrepareJob
{
    internal const string RoleEnvironmentVariable = "COUCHCOOP_TEXTURE_PREPARE";
    internal const string ManifestEnvironmentVariable = "COUCHCOOP_TEXTURE_PREPARE_MANIFEST";
    private const string StartedLine = "COUCHCOOP_TEXTURE_PREPARE_STARTED";
    private const string ProgressPrefix = "COUCHCOOP_TEXTURE_PREPARE_PROGRESS ";
    private const string CompletionPrefix = "COUCHCOOP_TEXTURE_PREPARE_COMPLETE ";
    private const string ErrorPrefix = "COUCHCOOP_TEXTURE_PREPARE_ERROR ";
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(2);
    private int _running;

    internal static int EncodeWorkers(int processorCount) => Math.Clamp(processorCount - 1, 1, 64);

    internal async Task<CouchCoopPhoneTextureManifest> RunAsync(
        string gameExe, string? forceSteam, StreamingSeatLaunch.Config config,
        CouchCoopPhoneTexturePrepareRequest request, IProgress<CouchCoopPhoneTextureManifest>? progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("Phone texture preparation is already running.");

        string? scratch = null;
        FileStream? scratchOwner = null;
        string? bridgeSocket = null;
        try
        {
            var hostProfile = HeadlessUserDirSeeder.ResolveHostUserDir()
                ?? throw new InvalidOperationException("The host user directory is unavailable.");
            (scratch, scratchOwner) = CreateScratch(Path.Combine(hostProfile, "couch-coop", "texture-prepare"));
            var profile = HeadlessUserDirSeeder.PrepareForTextureJob(Path.Combine(scratch, "profile"), request.DisabledRows)
                ?? throw new InvalidOperationException("Could not create an isolated profile for phone texture preparation.");

            var start = StartInfo(gameExe, forceSteam, config, scratch, profile, request,
                EncodeWorkers(Environment.ProcessorCount), CouchCoopModBuildIdentity.Current);
            start.Environment.TryGetValue("SPIRECTL_BRIDGE_SOCKET_PATH", out bridgeSocket);
            CouchCoopLog.Info($"phone texture prepare starting version={request.VersionName} modset={request.ModsetHash} "
                + $"workers={start.Environment["GRC_TEXTURE_ENCODE_WORKERS"]}");
            return await RunChildAsync(start, request.ManifestPath, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                scratchOwner?.Dispose();
                if (bridgeSocket is not null) File.Delete(bridgeSocket);
                if (scratch is not null && Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                CouchCoopLog.Stderr($"phone texture prepare cleanup: {exception.Message}");
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }
        }
    }

    internal static (string Path, FileStream Owner) CreateScratch(string root)
    {
        root = Path.GetFullPath(root);
        var identity = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
        using var gate = new Mutex(false, "couchcoop-texture-prepare-scratch-"
            + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))));
        // Serialize pruning with the interval between creating a directory and taking its owner lock.
        try { gate.WaitOne(); }
        catch (AbandonedMutexException) { }
        try
        {
            Directory.CreateDirectory(root);
            foreach (var entry in new DirectoryInfo(root).EnumerateDirectories())
            {
                if (!Guid.TryParseExact(entry.Name, "N", out _) || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                // A job only takes ownership of a new directory. Close the probe before deleting on Windows.
                try { using var owner = OpenScratchOwner(entry.FullName); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }

                try { entry.Delete(recursive: true); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    CouchCoopLog.Stderr($"phone texture prepare cleanup: {exception.Message}");
                }
            }

            var scratch = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(scratch);
            return (scratch, OpenScratchOwner(scratch));
        }
        finally { gate.ReleaseMutex(); }
    }

    private static FileStream OpenScratchOwner(string scratch) =>
        new(Path.Combine(scratch, ".owner"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    internal static ProcessStartInfo StartInfo(
        string gameExe, string? forceSteam, StreamingSeatLaunch.Config config, string scratch,
        HeadlessUserDirPrepareResult profile, CouchCoopPhoneTexturePrepareRequest request, int workers, string hostBuild)
    {
        var start = HeadlessClientManager.HeadlessGameStartInfo(
            gameExe, HeadlessClientManager.SeatGameArguments(null, forceSteam));
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;

        // Strip inherited CouchCoop roles and transport settings, along with all native capture settings.
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("COUCHCOOP_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [RoleEnvironmentVariable] = "1",
            [ManifestEnvironmentVariable] = request.ManifestPath,
            [CouchCoopModBuildIdentity.HostBuildEnvironmentVariable] = hostBuild,
            [RenderCaptureExtensionLoader.EnvironmentVariable] = config.Extension,
            ["GRC_MODE"] = "arm",
            ["GRC_STREAM_VERSION"] = StreamingSeatLaunch.StreamVersion.ToString(CultureInfo.InvariantCulture),
            ["GRC_TEXTURE_PREPARE_ONLY"] = "1",
            ["GRC_EVIDENCE_DIR"] = scratch,
            ["GRC_HOOK_LOG"] = "off",
            ["GRC_UNKNOWN_ITEM"] = "skip",
            ["GRC_TEXTURE_DECODE"] = "engine",
            ["GRC_TEXTURE_CACHE_DIR"] = request.CacheDirectory,
            ["GRC_TEXTURE_CACHE_MAX_BYTES"] = StreamingSeatLaunch.TextureCacheMaxBytes.ToString(CultureInfo.InvariantCulture),
            ["GRC_TEXTURE_CACHE_ENCODINGS"] = "uastc,opacity",
            ["GRC_TEXTURE_DELIVERY"] = "basis-uastc",
            ["GRC_TEXTURE_ENCODE_DRAIN"] = "1",
            ["GRC_TEXTURE_ENCODE_WORKERS"] = workers.ToString(CultureInfo.InvariantCulture),
            // Capture allows up to 16 workers for decoding and hashing.
            ["GRC_TEXTURE_WORKERS"] = Math.Min(16, workers).ToString(CultureInfo.InvariantCulture),
        };
        if (config.AbiTable is null) environment["GRC_CALIBRATION"] = config.Calibration;
        else environment["GRC_ABI_TABLE"] = config.AbiTable;
        StreamingSeatLaunch.Apply(start, environment);
        foreach (var (key, value) in profile.EnvironmentVariables) start.Environment[key] = value;
        // If the chosen mods include spirectl, give its bridge a private endpoint like a seat's.
        foreach (var (key, value) in HeadlessClientManager.SpirectlBridgeEndpointEnvironment(
                     0, OperatingSystem.IsWindows(), profile.SlotUserDir))
        {
            if (value is null) start.Environment.Remove(key);
            else start.Environment[key] = value;
        }
        HeadlessClientManager.ApplyMemoryTuning(start);
        return start;
    }

    internal static async Task<CouchCoopPhoneTextureManifest> RunChildAsync(
        ProcessStartInfo start, string manifestPath, IProgress<CouchCoopPhoneTextureManifest>? progress,
        CancellationToken cancellationToken, TimeSpan? startupTimeout = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var latest = (CouchCoopPhoneTextureManifest?)null;
        var completion = (CouchCoopPhoneTextureManifest?)null;
        string? error = null;
        using var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, line) =>
        {
            if (line.Data is not { } data) return;
            if (data == StartedLine)
            {
                started.TrySetResult();
                return;
            }
            if (data.StartsWith(ErrorPrefix, StringComparison.Ordinal))
            {
                error = data[ErrorPrefix.Length..];
                started.TrySetResult();
            }
            if (data.StartsWith(CompletionPrefix, StringComparison.Ordinal))
            {
                completion = CouchCoopPhoneTextureManifest.Decode(data[CompletionPrefix.Length..]);
                return;
            }
            if (!data.StartsWith(ProgressPrefix, StringComparison.Ordinal)
                || CouchCoopPhoneTextureManifest.Decode(data[ProgressPrefix.Length..]) is not { } snapshot)
                return;

            latest = snapshot;
            try { progress?.Report(snapshot); }
            catch (Exception exception) { CouchCoopLog.Stderr($"phone texture progress observer: {exception.Message}"); }
        };

        if (!process.Start()) throw new InvalidOperationException("Could not start the phone texture preparation process.");
        try
        {
            if (!process.HasExited) process.PriorityClass = ProcessPriorityClass.BelowNormal;
            process.BeginOutputReadLine();
            var exited = process.WaitForExitAsync();
            await Task.WhenAny(started.Task, exited).WaitAsync(startupTimeout ?? StartupTimeout, cancellationToken).ConfigureAwait(false);
            await exited.WaitAsync(cancellationToken).ConfigureAwait(false);

            if (process.ExitCode == 0 && completion is { } final && final.Completed == final.Total)
                return final;
            throw new InvalidOperationException(error ?? $"Phone texture preparation exited early ({process.ExitCode}).");
        }
        finally
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync().ConfigureAwait(false);

            if (completion is null && latest is { Finished: false } partial)
            {
                try { partial.Write(manifestPath); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    CouchCoopLog.Stderr($"phone texture prepare manifest: {exception.Message}");
                }
            }
        }
    }

    internal static void ReportChildStarted()
    {
        Console.WriteLine(StartedLine);
        Console.Out.Flush();
    }

    internal static void ReportChildProgress(CouchCoopPhoneTextureManifest manifest)
        => ReportChildManifest(ProgressPrefix, manifest);

    internal static void ReportChildCompletion(CouchCoopPhoneTextureManifest manifest)
        => ReportChildManifest(CompletionPrefix, manifest);

    private static void ReportChildManifest(string prefix, CouchCoopPhoneTextureManifest manifest)
    {
        Console.WriteLine(prefix + manifest.Encode());
        Console.Out.Flush();
    }

    internal static void ReportChildError(Exception exception)
    {
        Console.WriteLine(ErrorPrefix + exception.Message.Replace('\r', ' ').Replace('\n', ' '));
        Console.Out.Flush();
    }
}
