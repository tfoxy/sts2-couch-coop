using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CouchCoop.Mod.Session;

internal sealed record CouchCoopPhoneTextureManifest(
    int Total, Dictionary<string, int> Counts, bool Finished, DateTimeOffset Timestamp)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal int Completed => Counts.Values.Sum();
    internal int Failures => CountFailures(Counts);

    private static int CountFailures(Dictionary<string, int> counts) =>
        counts.GetValueOrDefault("failed") + counts.GetValueOrDefault("store-failed")
        + counts.GetValueOrDefault("cancelled") + counts.GetValueOrDefault("cache-miss");

    internal static string ModsetHash(IEnumerable<SeatModRowKey> rows)
    {
        var canonical = rows
            .Select(row => new SeatModRowKey(row.Id.ToUpperInvariant(), row.Source))
            .Distinct()
            .OrderBy(row => row.Id, StringComparer.Ordinal)
            .ThenBy(row => row.Source, StringComparer.Ordinal);
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(canonical)));
    }

    internal static string PathFor(string cacheDirectory, string versionName, string modsetHash)
        => Path.Combine(cacheDirectory, "versions", $"{versionName}+{modsetHash}.json");

    internal static CouchCoopPhoneTextureManifest? Read(string path)
    {
        try { return Decode(File.ReadAllText(path)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static bool HasOtherFinished(string currentPath)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        try
        {
            return Directory.EnumerateFiles(Path.GetDirectoryName(currentPath)!, "*.json")
                .Any(path => !string.Equals(path, currentPath, comparison) && Read(path) is { Finished: true });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static CouchCoopPhoneTextureManifest? Decode(string json)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<CouchCoopPhoneTextureManifest>(json, Json);
            if (manifest is null || manifest.Counts is null || manifest.Total < 0
                || manifest.Timestamp == default || manifest.Counts.Values.Any(count => count < 0))
                return null;
            var completed = manifest.Counts.Values.Sum(count => (long)count);
            if (completed > manifest.Total || (manifest.Finished && completed != manifest.Total))
                return null;
            return manifest.Failures == 0 ? manifest : manifest with { Finished = false };
        }
        catch (JsonException) { return null; }
    }

    internal string Encode() => JsonSerializer.Serialize(this, Json);

    internal void Write(string path)
    {
        var identity = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
        using var gate = new Mutex(false, "couchcoop-phone-textures-"
            + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))));
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(5)))
                throw new IOException("The phone texture manifest is busy.");
        }
        catch (AbandonedMutexException) { }

        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (!Finished && Read(path) is { Finished: true }) return;

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, Encode());
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            finally { gate.ReleaseMutex(); }
        }
    }
}
