namespace CouchCoop.Mod.Session;

/// <summary>Runs on the game main thread. Only accepted requests retain a texture until their signal arrives.</summary>
internal sealed class PhoneTexturePrepareSweep(
    IReadOnlyList<string> paths,
    int workers,
    Func<string, PhoneTexturePrepareSweep.Texture> load,
    Func<long, int> prepare,
    Func<int> disarm,
    Action<CouchCoopPhoneTextureManifest> report,
    Action<Action> defer)
{
    internal sealed record Texture(long Rid, IDisposable Lifetime);

    private static readonly string[] Statuses =
    [
        "encoded", "cache-hit", "declined-updated", "declined-format", "declined-small",
        "cache-miss", "failed", "store-failed", "unavailable", "cancelled",
    ];

    private readonly Dictionary<long, Texture> _pending = [];
    private readonly Dictionary<string, int> _counts = Statuses.ToDictionary(status => status, _ => 0, StringComparer.Ordinal);
    private int _next;
    private int _completed;
    private bool _draining;
    private bool _drained;

    internal static string[] OrderPaths(
        IEnumerable<string> atlasPages, IEnumerable<string> preload, IEnumerable<string> discovered,
        Func<string, bool> isTexture)
        => atlasPages.Concat(preload).Concat(discovered.Order(StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal).Where(isTexture).ToArray();

    internal void Start()
    {
        report(Snapshot());
        FillWindow();
    }

    internal void OnCompletion(long rid, string status)
    {
        // Capture still owns the signal dispatch. Releasing a texture or making another capture call can re-enter it.
        defer(() =>
        {
            if (!_pending.Remove(rid, out var texture)) return;
            texture.Lifetime.Dispose();
            Count(_counts.ContainsKey(status) || status.StartsWith("declined-", StringComparison.Ordinal) ? status : "failed");
            FillWindow();
        });
    }

    private void FillWindow()
    {
        if (_draining) return;
        while (_next < paths.Count && _pending.Count < 2 * workers)
            Submit(paths[_next++]);

        if (_next < paths.Count || _pending.Count != 0) return;
        _draining = true;
        report(Snapshot());
        var result = disarm();
        if (result != 0) throw new InvalidOperationException($"The texture capture refused to disarm ({result}).");
    }

    internal CouchCoopPhoneTextureManifest? Drained()
    {
        if (!_draining || _drained) return null;
        _drained = true;
        var final = Snapshot();
        return final with { Finished = final.Failures == 0 };
    }

    private void Submit(string path)
    {
        Texture texture;
        try { texture = load(path); }
        catch (Exception exception)
        {
            CouchCoopLog.Stderr($"phone texture preparation skipped {path}: {exception.Message}");
            Count("failed");
            return;
        }
        var accepted = false;
        try
        {
            accepted = texture.Rid != 0 && !_pending.ContainsKey(texture.Rid) && prepare(texture.Rid) == 0;
            if (accepted) _pending.Add(texture.Rid, texture);
            else Count("failed");
        }
        finally
        {
            if (!accepted) texture.Lifetime.Dispose();
        }
    }

    private void Count(string status)
    {
        _counts[status] = _counts.GetValueOrDefault(status) + 1;
        if (++_completed % 16 == 0) report(Snapshot());
    }

    private CouchCoopPhoneTextureManifest Snapshot()
        => new(paths.Count, new(_counts, StringComparer.Ordinal), false, DateTimeOffset.UtcNow,
            StreamingSeatLaunch.DefaultTextureDelivery);
}
