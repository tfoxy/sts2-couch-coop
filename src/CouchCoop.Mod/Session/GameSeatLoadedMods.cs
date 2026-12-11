using System.IO;
using CouchCoop.Mod.Runtime;
using MegaCrit.Sts2.Core.Modding;

namespace CouchCoop.Mod.Session;

internal sealed record GameSeatModInput(
    string? Id,
    string? Name,
    string Source,
    string Directory,
    string LoadState,
    bool AffectsGameplay,
    IEnumerable<string?>? DependencyIds = null);

/// <summary>A main-thread snapshot of the startup mod list, safe to read off-thread.</summary>
internal sealed class GameSeatLoadedMods : ISeatLoadedModSource
{
    private static int _captureScheduled;
    private static volatile GameSeatLoadedMods? _startupSnapshot;

    internal static GameSeatLoadedMods? StartupSnapshot => _startupSnapshot;

    private GameSeatLoadedMods(List<SeatModManifest> discovered, List<SeatLoadedMod> loaded)
    {
        Discovered = discovered.AsReadOnly();
        Loaded = loaded.AsReadOnly();
    }

    internal IReadOnlyList<SeatModManifest> Discovered { get; }
    internal IReadOnlyList<SeatLoadedMod> Loaded { get; }

    public IReadOnlyList<SeatLoadedMod> ReadLoadedMods() => Loaded;

    private static GameSeatLoadedMods Capture() => Map(ModManager.Mods.Select(mod => new GameSeatModInput(
        mod.manifest?.id, mod.manifest?.name, mod.modSource.ToString(), mod.path, mod.state.ToString(),
        mod.manifest?.affectsGameplay ?? true, mod.manifest?.dependencies?.Select(dependency => dependency?.id))));

    internal static GameSeatLoadedMods Map(IEnumerable<GameSeatModInput> mods)
    {
        var discovered = new List<SeatModManifest>();
        var loaded = new List<SeatLoadedMod>();
        foreach (var mod in mods)
        {
            if (mod.LoadState == nameof(ModLoadState.AddedAtRuntime) || string.IsNullOrWhiteSpace(mod.Id)) continue;

            var id = mod.Id.Trim();
            var name = string.IsNullOrWhiteSpace(mod.Name) ? null : mod.Name.Trim();
            var directory = NormalizeDirectory(mod.Directory);
            var source = SeatModInventory.NormalizeSource(mod.Source, directory);
            var dependencies = new List<string>();
            var affectsGameplay = mod.AffectsGameplay;
            foreach (var dependency in mod.DependencyIds ?? [])
            {
                if (string.IsNullOrWhiteSpace(dependency)) affectsGameplay = true;
                else dependencies.Add(dependency.Trim());
            }

            // Give the inventory a file-shaped path under the mod directory for its existing matching rules.
            discovered.Add(new SeatModManifest(id, name, affectsGameplay, dependencies.AsReadOnly(),
                Path.Combine(directory, "manifest.json"), source));
            if (mod.LoadState == nameof(ModLoadState.Loaded)) loaded.Add(new SeatLoadedMod(id, source, name, directory));
        }

        return new GameSeatLoadedMods(discovered, loaded);
    }

    internal static void ScheduleCapture()
    {
        if (Interlocked.Exchange(ref _captureScheduled, 1) != 0) return;

        try
        {
            // Wait for startup loading to finish before copying the discovered mods.
            GameDeferred.Post(() =>
            {
                try
                {
                    _startupSnapshot = Capture();
                }
                catch (Exception exception)
                {
                    LogUnavailable(exception);
                }
            });
        }
        catch (Exception exception)
        {
            LogUnavailable(exception);
        }
    }

    private static void LogUnavailable(Exception exception)
        => CouchCoopLog.Stderr($"seat mod snapshot unavailable: {exception.GetType().Name}: {exception.Message}");

    private static string NormalizeDirectory(string directory) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
}
