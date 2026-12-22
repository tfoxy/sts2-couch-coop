using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Session;

internal static class PhoneTexturePrepareTests
{
    private static int _checks;

    internal static async Task RunAsync()
    {
        _checks = 0;
        ResourceHeadersAvoidDiscoveryLoads();
        SweepOrdersLimitsAndDrains();
        RejectedLoadsDoNotHoldASlot();
        CompletionStatusesDetermineReadiness();
        LaunchUsesAnIsolatedProfileAndPrepareOnlyCapture();
        var root = Path.Combine(Path.GetTempPath(), "couch-prepare-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            ProfileUsesSeatModSelection(root);
            ManifestRoundTrips(root);
            ScratchPruningPreservesLiveJobs(root);
            await StartedLineEndsStartupDeadline(root);
            await StoreFailureReturnsDrainedResult(root);
            await CleanExitWithoutCompletionReportsChildError(root);
            await CancelReapsChildAndKeepsPartialProgress(root);
        }
        finally { Directory.Delete(root, recursive: true); }

        Console.WriteLine($"phone texture prepare: {_checks} checks passed");
    }

    private const string FakeChildError = "Render capture could not start the prepare stream.";

    private static readonly string[] Statuses =
    [
        "encoded", "cache-hit", "declined-updated", "declined-format", "declined-small",
        "cache-miss", "failed", "store-failed", "unavailable", "cancelled",
    ];

    private static void ResourceHeadersAvoidDiscoveryLoads()
    {
        var textureTypes = new[] { "AtlasTexture", "ImageTexture" };
        var cases = new (string Header, string Type, bool Accepted)[]
        {
            ("[gd_resource type=\"AtlasTexture\" format=3]", "AtlasTexture", false),
            ("[gd_resource type=\"ShaderMaterial\" format=3]", "ShaderMaterial", false),
            ("[gd_resource type=\"FontFile\" format=3]", "FontFile", false),
            ("\uFEFF; a comment\r\n[gd_resource format=3\n type=\"ImageTexture\"]", "ImageTexture", true),
            ("[gd_scene load_steps=2 format=3]", "PackedScene", false),
        };
        foreach (var (header, expected, accepted) in cases)
        {
            var type = PhoneTexturePrepareInstance.ReadResourceTypeHeader(Encoding.UTF8.GetBytes(header));
            Check(type == expected, $"reads the text header for {expected}");
            Check(PhoneTexturePrepareInstance.IsTextureResource(type, textureTypes.Contains, UnexpectedLoad) == accepted,
                $"classifies {expected} from its header alone");
        }

        foreach (var bigEndian in new[] { false, true })
        {
            var typeBytes = "AtlasTexture\0"u8;
            var header = new byte[28 + typeBytes.Length];
            "RSRC"u8.CopyTo(header);
            if (bigEndian)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 1);
                BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(24), (uint)typeBytes.Length);
            }
            else BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), (uint)typeBytes.Length);
            typeBytes.CopyTo(header.AsSpan(28));
            var type = PhoneTexturePrepareInstance.ReadResourceTypeHeader(header);
            Check(type == "AtlasTexture", $"reads the binary atlas type with bigEndian={bigEndian}");
            Check(!PhoneTexturePrepareInstance.IsTextureResource(type, textureTypes.Contains, UnexpectedLoad),
                "a binary atlas region also needs no discovery load");
            Check(PhoneTexturePrepareInstance.ReadResourceTypeHeader(header.AsSpan(0, 28)) is null,
                "a truncated binary header gives no type");
        }

        var unreadable = PhoneTexturePrepareInstance.ReadResourceTypeHeader("RSCC"u8);
        var fallbackCalled = false;
        Check(PhoneTexturePrepareInstance.IsTextureResource(unreadable, textureTypes.Contains, () => fallbackCalled = true)
            && fallbackCalled, "an unreadable header falls back to checking the loaded resource");

        static bool UnexpectedLoad() => throw new Exception("A readable resource header must avoid a discovery load.");
    }

    private static void SweepOrdersLimitsAndDrains()
    {
        var paths = PhoneTexturePrepareSweep.OrderPaths(
            ["atlas-1", "atlas-2", "notes.txt"], ["atlas-2", "ui", "missing.png"],
            ["z", "a", "ui", "b", "f", "c", "d", "material.tres", "scene.res", "audio.ogg", "g"],
            path => !Path.HasExtension(path));
        Check(paths.SequenceEqual(["atlas-1", "atlas-2", "ui", "a", "b", "c", "d", "f", "g", "z"]),
            "priority, deduplication and texture-only totals across all three sources");
        var capture = new FakeCapture();
        var reports = new List<CouchCoopPhoneTextureManifest>();
        var deferred = new Queue<Action>();
        var sweep = new PhoneTexturePrepareSweep(paths, 2, capture.Load, capture.Prepare, capture.Disarm, reports.Add, deferred.Enqueue);

        sweep.Start();
        Check(capture.Loaded.SequenceEqual(paths.Take(4)), "two outstanding requests per worker");
        Check(capture.Live == 4 && capture.DrainCalls == 0, "accepted textures stay alive");
        Check(reports is [{ Total: 10, Completed: 0, Finished: false, Codec: "astc" }],
            "initial progress counts textures only and identifies the codec");

        var order = new long[] { 3, 1, 2, 4, 5, 6, 7, 8, 9, 10 };
        for (var index = 0; index < order.Length; index++)
        {
            var live = capture.Live;
            var loaded = capture.Loaded.Count;
            sweep.OnCompletion(order[index], Statuses[index]);
            sweep.OnCompletion(order[index], "failed");
            Check(capture.Live == live && capture.Loaded.Count == loaded && capture.DrainCalls == 0,
                "receiving a completion never releases, submits, or disarms before the deferred callback");
            while (deferred.TryDequeue(out var complete)) complete();
            Check(capture.Live == live - 1 + (capture.Loaded.Count - loaded), "deferred completion frees one texture");
            Check(capture.Live <= 4, "out-of-order completion refills only the freed capacity");
        }

        Check(capture.Loaded.SequenceEqual(paths), "the remaining textures load once in order");
        Check(capture.Live == 0 && capture.DrainCalls == 1, "disarm is requested once after all completions");
        Check(reports[^1] is { Completed: 10, Finished: false }, "completion count does not imply drain");
        var final = sweep.Drained()!;
        Check(final is { Finished: false, Failures: 4 } && sweep.Drained() is null,
            "drain returns one unfinished manifest when the sweep had failures");
        foreach (var status in Statuses) Check(final.Counts[status] == 1, $"counts {status}");
    }

    private static void ProfileUsesSeatModSelection(string root)
    {
        const string source = "mods_directory";
        var xdg = Path.Combine(root, "xdg");
        var hostUser = Path.Combine(xdg, "SlayTheSpire2");
        var settings = Path.Combine("default", "1", "settings.save");
        var hostSettings = Path.Combine(hostUser, settings);
        var profileBase = Path.Combine(root, "prepare scratch", "profile");
        const string original = """
            { "mod_settings": { "mod_list": [
                { "id": "extras", "source": "mods_directory", "is_enabled": true },
                { "id": "content", "source": "mods_directory", "is_enabled": true }
            ] } }
            """;
        Directory.CreateDirectory(Path.GetDirectoryName(hostSettings)!);
        File.WriteAllText(hostSettings, original);
        Directory.CreateDirectory(Path.Combine(hostUser, "shader_cache"));
        var profile = HeadlessUserDirSeeder.Prepare(0, HeadlessUserDirPlatform.Linux,
            key => key == "XDG_DATA_HOME" ? xdg : null, _ => root,
            hostChosenSeatModRows: [new("extras", source)], isolatedBase: profileBase);
        Check(profile?.SlotBase == profileBase && profile.HostUserDir == hostUser, "the prepare profile is inside its unique scratch");
        Check(profile!.EnvironmentVariables["XDG_DATA_HOME"] == profileBase, "the game resolves user:// in scratch");
        Check(profile.EnvironmentVariables["TMPDIR"] == Path.Combine(Path.GetDirectoryName(profileBase)!, "temp")
            && Directory.Exists(profile.EnvironmentVariables["TMPDIR"]), "native libraries get a private scratch directory");
        Check(!Directory.Exists(Path.Combine(profile.SlotUserDir, "shader_cache")), "the child does not share the host's shader cache");
        var rows = SeatModList.ReadRows(File.ReadAllText(Path.Combine(profile.SlotUserDir, settings)), out _);
        Check(rows is [{ Id: "extras", IsEnabled: false }, { Id: "content", IsEnabled: true }],
            "the prepare profile applies the seats' disabled mods");
        Check(File.ReadAllText(hostSettings) == original, "profile preparation preserves host settings");
    }

    private static void RejectedLoadsDoNotHoldASlot()
    {
        var capture = new FakeCapture { Reject = true };
        var reports = new List<CouchCoopPhoneTextureManifest>();
        var deferred = new Queue<Action>();
        var sweep = new PhoneTexturePrepareSweep(["missing", "rejected", "cached"], 1,
            path => path == "missing" ? throw new IOException(path) : capture.Load(path),
            capture.Prepare, capture.Disarm, reports.Add, deferred.Enqueue);

        sweep.Start();
        Check(capture.Live == 1 && capture.DrainCalls == 0 && capture.Loaded.Count == 2,
            "a failed load and a refused submission release capacity immediately");
        sweep.OnCompletion(2, "cache-hit");
        deferred.Dequeue().Invoke();
        var final = sweep.Drained()!;
        Check(final is { Total: 3, Completed: 3, Finished: false, Failures: 2 }, "load and submission failures prevent readiness");
        Check(final.Counts["failed"] == 2 && final.Counts["declined-format"] == 0
            && final.Counts["cache-hit"] == 1, "load and submission failures are distinct from declined formats");

        var drainRefused = new PhoneTexturePrepareSweep([], 1, capture.Load, _ => 0, () => 3, reports.Add, deferred.Enqueue);
        try
        {
            drainRefused.Start();
            throw new Exception("Expected the refused disarm to fail.");
        }
        catch (InvalidOperationException)
        {
            Check(!reports[^1].Finished, "refused disarm leaves the job unfinished");
        }
    }

    private static void CompletionStatusesDetermineReadiness()
    {
        foreach (var status in Statuses.Append("declined-example"))
        {
            var capture = new FakeCapture();
            var deferred = new Queue<Action>();
            var sweep = new PhoneTexturePrepareSweep(["texture"], 1, capture.Load, capture.Prepare, capture.Disarm,
                _ => { }, deferred.Enqueue);
            sweep.Start();
            sweep.OnCompletion(1, status);
            deferred.Dequeue().Invoke();
            var final = sweep.Drained()!;
            var finished = status is not ("failed" or "store-failed" or "cancelled" or "cache-miss");
            Check(final.Completed == 1 && final.Counts[status] == 1, $"drained sweep records {status}");
            Check(final.Finished == finished, $"readiness after {status}");
            Check(CouchCoopPhoneTextureManifest.Decode((final with { Finished = true }).Encode()) is { } read
                && read.Finished == finished && read.Counts[status] == 1, $"manifest round-trip after {status}");
        }
    }

    private static void LaunchUsesAnIsolatedProfileAndPrepareOnlyCapture()
    {
        var root = Path.GetFullPath("phone texture work");
        var profile = new HeadlessUserDirPrepareResult(Path.Combine(root, "profile"), Path.Combine(root, "user-dir"),
            new Dictionary<string, string> { ["XDG_DATA_HOME"] = Path.Combine(root, "profile") });
        var request = new CouchCoopPhoneTexturePrepareRequest(Path.Combine(root, "textures"), "v0.111.0", "hash", []);
        var config = new StreamingSeatLaunch.Config("capture.gdextension", "calibration");
        var inherited = new[] { "GRC_STREAM_OUT", "GRC_STREAM_PATCH_OUT", "GRC_STREAM_BIN_OUT", "GRC_RESOURCE_STORE_DIR",
            "GRC_RESOURCE_MAX_PAYLOAD_BYTES", "GRC_LIVE_LISTEN", "GRC_LIVE_WT_LISTEN", "COUCHCOOP_JOIN_HOST",
            "COUCHCOOP_HEADLESS_CLIENT", "COUCHCOOP_HEADLESS_CONTROL_URL", StreamingSeatRole.EnvironmentVariable };
        var previous = inherited.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            foreach (var key in inherited) Environment.SetEnvironmentVariable(key, "inherited");
            var start = CouchCoopPhoneTexturePrepareJob.StartInfo("game", "off", config, root, profile, request,
                CouchCoopPhoneTexturePrepareJob.EncodeWorkers(4), "host");
            Check(start.FileName == "game" && start.Arguments == "--headless --force-steam off" && !start.UseShellExecute,
                "headless game command follows the host Steam mode");
            Check(start.RedirectStandardInput && start.RedirectStandardOutput, "owner pipe and event-driven stdout");
            Check(inherited.All(key => !start.Environment.ContainsKey(key)),
                "prepare-only leaves sinks and stores unset and uses the capture's default payload limit");
            var expected = new Dictionary<string, string>
            {
                ["COUCHCOOP_TEXTURE_PREPARE"] = "1",
                ["COUCHCOOP_TEXTURE_PREPARE_MANIFEST"] = request.ManifestPath,
                ["COUCHCOOP_HOST_MOD_BUILD"] = "host",
                ["COUCHCOOP_RENDER_CAPTURE_EXTENSION"] = "capture.gdextension",
                ["XDG_DATA_HOME"] = profile.SlotBase,
                ["GRC_MODE"] = "arm",
                ["GRC_CALIBRATION"] = "calibration",
                ["GRC_STREAM_VERSION"] = "24",
                ["GRC_TEXTURE_PREPARE_ONLY"] = "1",
                ["GRC_EVIDENCE_DIR"] = root,
                ["GRC_TEXTURE_DECODE"] = "engine",
                ["GRC_TEXTURE_CACHE_DIR"] = request.CacheDirectory,
                ["GRC_TEXTURE_CACHE_MAX_BYTES"] = "1073741824",
                ["GRC_TEXTURE_CACHE_ENCODINGS"] = "astc,opacity",
                ["GRC_TEXTURE_DELIVERY"] = "astc",
                ["GRC_OPACITY_MAPS"] = "on",
                ["GRC_TEXTURE_ENCODE_DRAIN"] = "1",
                ["GRC_TEXTURE_ENCODE_WORKERS"] = "3",
                ["GRC_TEXTURE_WORKERS"] = "3",
            };
            foreach (var (key, value) in expected) Check(start.Environment[key] == value, $"launch sets {key}");

            var largerHost = CouchCoopPhoneTexturePrepareJob.StartInfo("game", "off", config, root, profile, request,
                CouchCoopPhoneTexturePrepareJob.EncodeWorkers(32), "host");
            Check(largerHost.Environment["GRC_TEXTURE_ENCODE_WORKERS"] == "31", "32 processors allow 31 encode workers");
            Check(largerHost.Environment["GRC_TEXTURE_WORKERS"] == "16", "32 processors cap decode workers at 16");

            var derived = CouchCoopPhoneTexturePrepareJob.StartInfo(
                "game", null, config with { AbiTable = "abi" }, root, profile, request, 1, "host");
            Check(derived.Arguments == "--headless" && derived.Environment["GRC_ABI_TABLE"] == "abi"
                && !derived.Environment.ContainsKey("GRC_CALIBRATION"), "same calibration fallback as seats");
        }
        finally
        {
            for (var index = 0; index < inherited.Length; index++)
                Environment.SetEnvironmentVariable(inherited[index], previous[index]);
        }
        foreach (var (processors, workers) in new[] { (1, 1), (2, 1), (5, 4), (65, 64), (128, 64) })
            Check(CouchCoopPhoneTexturePrepareJob.EncodeWorkers(processors) == workers, $"worker budget for {processors} CPUs");
    }

    private static void ManifestRoundTrips(string root)
    {
        SeatModRowKey[] mods = [new("Alpha", "Local"), new("Beta", "SteamWorkshop")];
        var hash = CouchCoopPhoneTextureManifest.ModsetHash(mods);
        Check(hash == CouchCoopPhoneTextureManifest.ModsetHash([new("beta", "SteamWorkshop"), new("alpha", "Local")]),
            "modset hash ignores order and id casing");
        Check(hash != CouchCoopPhoneTextureManifest.ModsetHash(mods.Take(1)), "disabled mod changes hash");
        Check(hash != CouchCoopPhoneTextureManifest.ModsetHash([mods[0], new("Beta", "Local")]), "mod source changes hash");

        var path = CouchCoopPhoneTextureManifest.PathFor(root, "v0.111.0", hash);
        Check(path == Path.Combine(root, "versions", $"v0.111.0+{hash}.json"), "version and modset locate the manifest");
        var timestamp = new DateTimeOffset(2026, 12, 6, 13, 30, 0, TimeSpan.Zero);
        var completedStatuses = new[] { "encoded", "cache-hit", "declined-updated", "declined-format", "declined-small", "unavailable" };
        var finished = new CouchCoopPhoneTextureManifest(6, completedStatuses.ToDictionary(status => status, _ => 1), true, timestamp, "astc");
        finished.Write(path);
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        Check(json.RootElement.GetProperty("finished").GetBoolean()
            && json.RootElement.GetProperty("total").GetInt32() == 6
            && json.RootElement.GetProperty("timestamp").GetDateTimeOffset() == timestamp
            && json.RootElement.GetProperty("codec").GetString() == "astc", "manifest schema, codec and timestamp");
        Check(CouchCoopPhoneTextureManifest.Read(path) is { Finished: true, Completed: 6 } read
            && completedStatuses.All(status => read.Counts[status] == 1), "manifest keeps every result");
        (finished with { Finished = false, Counts = new() { ["cache-hit"] = 1 } }).Write(path);
        Check(CouchCoopPhoneTextureManifest.Read(path) is { Finished: true, Completed: 6 },
            "cancellation cannot overwrite a finished manifest");
        var legacy = finished with { Total = 1, Counts = new() { ["failed"] = 1 } };
        Check(CouchCoopPhoneTextureManifest.Decode(legacy.Encode()) is { Finished: false },
            "an earlier manifest marked finished despite a failure cannot advertise readiness");

        const string oldJson = """{"total":1,"counts":{"cache-hit":1},"finished":true,"timestamp":"2026-12-06T13:30:00Z"}""";
        File.WriteAllText(path, oldJson);
        Check(CouchCoopPhoneTextureManifest.Read(path) is null, "a manifest without a codec cannot establish ASTC readiness");
        Check(File.ReadAllText(path) == oldJson, "reading a legacy manifest leaves it on disk");
        var priorCodec = (finished with { Codec = "uastc" }).Encode();
        File.WriteAllText(path, priorCodec);
        Check(CouchCoopPhoneTextureManifest.Read(path) is null, "a different codec cannot establish ASTC readiness");
        Check(File.ReadAllText(path) == priorCodec, "reading a different codec leaves it on disk");
        (finished with { Finished = false, Counts = new() { ["cache-hit"] = 1 } }).Write(path);
        Check(CouchCoopPhoneTextureManifest.Read(path) is { Codec: "astc", Finished: false, Completed: 1 },
            "partial ASTC preparation can replace a prior codec's finished manifest");
    }

    private static ProcessStartInfo FakeChildStart(string mode, string path)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
        };
        if (Path.GetFileNameWithoutExtension(start.FileName) == "dotnet")
            start.ArgumentList.Add(typeof(PhoneTexturePrepareTests).Assembly.Location);
        start.ArgumentList.Add("phone-texture-prepare-test-child");
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(path);
        return start;
    }

    private static void ScratchPruningPreservesLiveJobs(string root)
    {
        var scratchRoot = Path.Combine(root, "texture-prepare");
        var (abandoned, deadOwner) = CouchCoopPhoneTexturePrepareJob.CreateScratch(scratchRoot);
        deadOwner.Dispose();
        var legacy = Path.Combine(scratchRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "prepare.rs9"), "old recording");

        var (live, liveOwner) = CouchCoopPhoneTexturePrepareJob.CreateScratch(scratchRoot);
        using (liveOwner)
        {
            Check(!Directory.Exists(abandoned) && !Directory.Exists(legacy),
                "starting a job removes abandoned scratch with and without an owner file");
            var profile = Path.Combine(live, "profile");
            Directory.CreateDirectory(profile);
            var (next, nextOwner) = CouchCoopPhoneTexturePrepareJob.CreateScratch(scratchRoot);
            using (nextOwner)
                Check(Directory.Exists(next) && Directory.Exists(profile), "pruning preserves a live owner's scratch");
        }
    }

    private static async Task StartedLineEndsStartupDeadline(string root)
    {
        var path = Path.Combine(root, "slow-discovery.json");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        CouchCoopPhoneTextureManifest? snapshot = null;
        var result = await CouchCoopPhoneTexturePrepareJob.RunChildAsync(FakeChildStart("slow-discovery", path), path,
            new InlineProgress(value => snapshot = value), stop.Token, startupTimeout: TimeSpan.FromSeconds(2));
        Check(snapshot is { Total: 1, Completed: 0 } && result is { Total: 1, Completed: 1, Finished: true },
            "an armed child can discover resources past the startup deadline and complete normally");
    }

    private static async Task StoreFailureReturnsDrainedResult(string root)
    {
        var path = Path.Combine(root, "store-failed.json");
        var result = await CouchCoopPhoneTexturePrepareJob.RunChildAsync(
            FakeChildStart("store-failed", path), path, null, CancellationToken.None);
        Check(result is { Total: 1, Completed: 1, Failures: 1, Finished: false },
            "host receives the final result even if an encode could not be stored");
        Check(CouchCoopPhoneTextureManifest.Read(path) is { Finished: false } manifest && manifest.Counts["store-failed"] == 1,
            "the child's drained failure is recorded in the unfinished manifest");
    }

    private static async Task CleanExitWithoutCompletionReportsChildError(string root)
    {
        var path = Path.Combine(root, "child-error.json");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await CouchCoopPhoneTexturePrepareJob.RunChildAsync(FakeChildStart("error", path), path, null, stop.Token);
            throw new Exception("Expected the prepare job to fail without a completion line.");
        }
        catch (InvalidOperationException exception)
        {
            Check(exception.Message == FakeChildError, "a child that exits zero without completion fails with its reported error");
        }
    }

    private static async Task CancelReapsChildAndKeepsPartialProgress(string root)
    {
        var manifest = Path.Combine(root, "cancelled.json");
        var pidPath = Path.Combine(root, "pid");
        var start = FakeChildStart("cancel", pidPath);

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var seen = false;
        var progress = new InlineProgress(snapshot =>
        {
            seen = snapshot is { Total: 3, Completed: 1, Finished: false };
            stop.Cancel();
        });
        try
        {
            await CouchCoopPhoneTexturePrepareJob.RunChildAsync(start, manifest, progress, stop.Token);
            throw new Exception("Expected the prepare job to be cancelled.");
        }
        catch (OperationCanceledException)
        {
            Check(seen, "an actual child stdout event reached the observer");
        }

        var pid = int.Parse(File.ReadAllText(pidPath), System.Globalization.CultureInfo.InvariantCulture);
        Check(!ProcessIsAlive(pid), "cancellation kills and reaps the child before returning");
        Check(CouchCoopPhoneTextureManifest.Read(manifest) is { Total: 3, Completed: 1, Finished: false },
            "cancellation leaves the last reported counts in an unfinished manifest");
    }

    internal static async Task RunFakeChildAsync(string mode, string path)
    {
        CouchCoopPhoneTexturePrepareJob.ReportChildStarted();
        if (mode == "slow-discovery")
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            CouchCoopPhoneTexturePrepareJob.ReportChildProgress(new(1, new(), false, DateTimeOffset.UtcNow, "astc"));
            var final = new CouchCoopPhoneTextureManifest(1, new() { ["cache-hit"] = 1 }, true, DateTimeOffset.UtcNow, "astc");
            final.Write(path);
            CouchCoopPhoneTexturePrepareJob.ReportChildCompletion(final);
            return;
        }
        if (mode == "store-failed")
        {
            var final = new CouchCoopPhoneTextureManifest(1, new() { ["store-failed"] = 1 }, false, DateTimeOffset.UtcNow, "astc");
            final.Write(path);
            CouchCoopPhoneTexturePrepareJob.ReportChildCompletion(final);
            return;
        }
        if (mode == "error")
        {
            CouchCoopPhoneTexturePrepareJob.ReportChildError(new InvalidOperationException(FakeChildError));
            return;
        }
        File.WriteAllText(path, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        CouchCoopPhoneTexturePrepareJob.ReportChildProgress(new(3, new() { ["encoded"] = 1 }, false, DateTimeOffset.UtcNow, "astc"));
        await Task.Delay(Timeout.InfiniteTimeSpan);
    }

    private static bool ProcessIsAlive(int pid)
    {
        try
        {
            using var child = Process.GetProcessById(pid);
            return !child.HasExited;
        }
        catch (ArgumentException) { return false; }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException($"phone texture prepare: {description}");
        _checks++;
    }

    private sealed class InlineProgress(Action<CouchCoopPhoneTextureManifest> report) : IProgress<CouchCoopPhoneTextureManifest>
    {
        public void Report(CouchCoopPhoneTextureManifest value) => report(value);
    }

    private sealed class FakeCapture
    {
        internal readonly List<string> Loaded = [];
        internal int Live;
        internal int DrainCalls;
        internal bool Reject;

        internal PhoneTexturePrepareSweep.Texture Load(string path)
        {
            Loaded.Add(path);
            Live++;
            return new(Loaded.Count, new Lifetime(this));
        }

        internal int Prepare(long rid) => Reject && rid == 1 ? 44 : 0;

        internal int Disarm()
        {
            DrainCalls++;
            return 0;
        }

        private sealed class Lifetime(FakeCapture capture) : IDisposable
        {
            public void Dispose() => capture.Live--;
        }
    }
}
