using System.Diagnostics;
using System.Text.Json;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;

internal static class StreamTextureLaunchTests
{
    private static int _checks;
    private static readonly string[] CacheKeys =
        ["GRC_TEXTURE_CACHE_DIR", "GRC_TEXTURE_CACHE_MAX_BYTES", "GRC_TEXTURE_CACHE_ENCODINGS"];
    private static readonly string[] GeneratedTextureKeys = [.. CacheKeys, "GRC_TEXTURE_ENCODE_WORKERS", "GRC_OPACITY_MAPS"];

    internal static void Run()
    {
        _checks = 0;
        DeliveryAndThreadBudgetReachTheSeat();
        UnusableSharedCacheLeavesTheSeatStreaming();
        SharedCacheSurvivesVersionRetirementAndCountsAgainstQuota();
        Console.WriteLine($"stream texture launch: {_checks} checks passed");
    }

    private static void DeliveryAndThreadBudgetReachTheSeat()
    {
        var config = new StreamingSeatLaunch.Config("extension", "calibration");
        var cacheDirectory = Path.GetFullPath(Path.Combine("cache", "textures"));
        var cases = new (string? Override, string Delivery)[]
        {
            (null, "astc"),
            ("astc", "astc"),
            ("uastc", "astc"),
            ("passthrough", "passthrough"),
            ("rgba", "rgba"),
            ("unknown", "astc"),
        };
        foreach (var (deliveryOverride, delivery) in cases)
        {
            var probes = 0;
            var textures = new StreamingSeatLaunch.TextureLaunch(() => { probes++; return cacheDirectory; },
                deliveryOverride, ProcessorCount: 4, SeatCount: 3);
            var launch = StreamingSeatLaunch.Environment(config, 13366, "evidence", [], textures: textures);
            var seat = new ProcessStartInfo();
            foreach (var key in GeneratedTextureKeys) seat.Environment[key] = "inherited";
            seat.Environment["GRC_TEXTURE_ENCODE_DRAIN"] = "1";
            seat.Environment["GRC_TEXTURE_PREPARE_ONLY"] = "1";
            StreamingSeatLaunch.Apply(seat, launch);
            Check(seat.Environment["GRC_TEXTURE_DELIVERY"] == delivery, $"texture delivery for {deliveryOverride ?? "unset"}");
            Check(!seat.Environment.ContainsKey("GRC_TEXTURE_ENCODE_DRAIN") && !seat.Environment.ContainsKey("GRC_TEXTURE_PREPARE_ONLY"),
                "the seat never inherits preparation settings");
            Check(seat.Environment["GRC_RESOURCE_MAX_PAYLOAD_BYTES"] == "268435456", "each seat keeps its 256 MiB payload limit");
            if (delivery != "astc")
            {
                Check(probes == 0 && GeneratedTextureKeys.All(key => !seat.Environment.ContainsKey(key)),
                    $"{delivery} bypasses the cache and clears inherited settings");
                continue;
            }

            Check(probes == 1, "ASTC checks that the cache is writable");
            Check(seat.Environment["GRC_TEXTURE_CACHE_DIR"] == cacheDirectory, "the shared cache replaces an inherited path");
            Check(seat.Environment["GRC_TEXTURE_CACHE_MAX_BYTES"] == "1073741824", "the capture gets a 1 GiB budget");
            Check(seat.Environment["GRC_TEXTURE_CACHE_ENCODINGS"] == "astc,opacity", "seats persist ASTC variants and their opacity proofs");
            Check(seat.Environment["GRC_OPACITY_MAPS"] == "on", "ASTC seats send opacity proofs");
            Check(seat.Environment["GRC_TEXTURE_ENCODE_WORKERS"] == "0", "the seat only looks up textures when all processors are occupied");

            var spare = StreamingSeatLaunch.Environment(config, 13366, "evidence", [], textures: textures with { ProcessorCount = 5 });
            Check(spare["GRC_TEXTURE_ENCODE_WORKERS"] == "1", "one spare processor permits one encode worker");
        }

        var host = StreamingSeatLaunch.HostEnvironment(config, "evidence", []);
        Check(!host.ContainsKey("GRC_TEXTURE_DELIVERY") && GeneratedTextureKeys.All(key => !host.ContainsKey(key)),
            "the host capture does not receive seat texture settings");
    }

    private static void UnusableSharedCacheLeavesTheSeatStreaming()
    {
        var baseRoot = Path.Combine(Path.GetTempPath(), "couch-stream-textures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseRoot);
        var textureRoot = CouchCoopCacheRoot.TextureRootFor(baseRoot);
        var previous = Environment.GetEnvironmentVariable(CouchCoopCacheRoot.RootEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(CouchCoopCacheRoot.RootEnvironmentVariable, baseRoot);
            Check(CouchCoopCacheRoot.DefaultWritableTextureRoot() == textureRoot && Directory.Exists(textureRoot),
                "the host creates and checks the shared cache directory");
            Check(!Directory.EnumerateFileSystemEntries(textureRoot).Any(), "the write check cleans up its probe");
            Directory.Delete(textureRoot);
            File.WriteAllText(textureRoot, "not a cache directory");
            Check(CouchCoopCacheRoot.DefaultWritableTextureRoot() is null, "the prepare request cannot use a regular file as a cache");

            var config = new StreamingSeatLaunch.Config("extension", "calibration");
            var textures = new StreamingSeatLaunch.TextureLaunch(CouchCoopCacheRoot.DefaultWritableTextureRoot,
                null, ProcessorCount: 5, SeatCount: 3);
            foreach (var (processors, workers) in new[] { (5, "1"), (4, "0") })
            {
                var launch = StreamingSeatLaunch.Environment(config, 13366, "evidence", [],
                    textures: textures with { ProcessorCount = processors });
                var seat = new ProcessStartInfo();
                foreach (var key in GeneratedTextureKeys.Append("GRC_TEXTURE_DELIVERY")) seat.Environment[key] = "inherited";
                StreamingSeatLaunch.Apply(seat, launch);
                Check(seat.Environment["GRC_TEXTURE_DELIVERY"] == "astc", "an unusable cache still allows ASTC delivery");
                Check(CacheKeys.All(key => !seat.Environment.ContainsKey(key)), "an unusable cache clears inherited cache settings");
                Check(seat.Environment["GRC_TEXTURE_ENCODE_WORKERS"] == workers, "worker reserve also applies without a cache");
                Check(seat.Environment["GRC_OPACITY_MAPS"] == "on", "uncached ASTC seats still send opacity proofs");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(CouchCoopCacheRoot.RootEnvironmentVariable, previous);
            Directory.Delete(baseRoot, recursive: true);
        }
    }

    private static void SharedCacheSurvivesVersionRetirementAndCountsAgainstQuota()
    {
        var baseRoot = Path.Combine(Path.GetTempPath(), "couch-stream-textures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseRoot);
        try
        {
            var textures = CouchCoopCacheRoot.TextureRootFor(baseRoot);
            Check(textures == Path.Combine(baseRoot, "textures"), "the texture cache is directly under the cache base");
            Check(CouchCoopCacheRoot.DirectoryNameFor("Textures.") is null,
                "version names cannot claim the shared texture directory even with Windows path normalization");
            Directory.CreateDirectory(textures);
            var variantPath = Path.Combine(textures, "variant.ktx2");
            File.WriteAllBytes(variantPath, new byte[4097]);

            var content = new CouchCoopCacheContent("v0.1.0", 1, CouchCoopCacheRoot.CacheVersion, 1);
            var first = CouchCoopCacheRoot.ResolveOnce(baseRoot, content, _ => { });
            var second = CouchCoopCacheRoot.ResolveOnce(baseRoot, content with { GameVersion = "v0.2.0" }, _ => { });
            var third = CouchCoopCacheRoot.ResolveOnce(baseRoot, content with { GameVersion = "v0.3.0" }, _ => { });
            Check(new[] { first, second, third }.All(version => Path.GetDirectoryName(version.VersionRoot) == baseRoot
                    && version.VersionRoot != textures), "every version is a sibling of the texture cache");
            Check(!Directory.Exists(first.VersionRoot) && Directory.Exists(second.VersionRoot) && Directory.Exists(third.VersionRoot),
                "the cap keeps two game versions alongside the texture cache");

            var refreshed = CouchCoopCacheRoot.ResolveOnce(baseRoot,
                content with { GameVersion = "v0.3.0", MainAssemblyHash = 2 }, _ => { });
            Check(File.Exists(variantPath), "retiring a version and refreshing a stamp both preserve shared variants");

            using var reservation = refreshed.Quota!.TryReserve(1);
            Check(reservation is not null, "the version quota admits a small reservation");
            using var state = JsonDocument.Parse(File.ReadAllText(Path.Combine(refreshed.VersionRoot!, ".cache-budget", "state.json")));
            Check(state.RootElement.GetProperty("UsedBytes").GetInt64() == 3 * 4096,
                "the quota counts the stamp and the shared variant once each, rounded to allocation units");
        }
        finally
        {
            try { Directory.Delete(baseRoot, recursive: true); }
            catch (IOException) { /* The background trash sweep can overlap cleanup. */ }
        }
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new Exception($"StreamTextureLaunchTests: {label}");
        _checks++;
    }
}
