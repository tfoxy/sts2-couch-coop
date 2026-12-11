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
    private static int _parityScheduled;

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

    internal static void ScheduleParityCheck()
    {
        if (Interlocked.Exchange(ref _parityScheduled, 1) != 0) return;

        try
        {
            // Wait for startup loading to finish before copying any game state.
            GameDeferred.Post(() =>
            {
                try
                {
                    var snapshot = Capture();
                    _ = Task.Run(snapshot.LogParity);
                }
                catch (Exception exception)
                {
                    LogUnavailable("snapshot", exception);
                }
            });
        }
        catch (Exception exception)
        {
            LogUnavailable("schedule", exception);
        }
    }

    private void LogParity()
    {
        try
        {
            CouchCoopLog.Info(DescribeParity(SeatModInventory.ResolveRoots()));
        }
        catch (Exception exception)
        {
            LogUnavailable("compare", exception);
        }
    }

    private static void LogUnavailable(string stage, Exception exception)
        => CouchCoopLog.Info($"seat-mod-source inventory=diff(unavailable) manifests unavailable"
            + $" stage={stage} error={exception.GetType().Name}: {exception.Message.ReplaceLineEndings(" ")}");

    internal string DescribeParity(SeatModInventoryRoots roots)
    {
        var walked = SeatModInventory.ReadManifests(roots, []);
        var rows = string.IsNullOrWhiteSpace(roots.HostUserDir) ? null : SeatModInventory.ReadHostRows(roots.HostUserDir);
        var inventory = rows is null ? "diff(host_mod_list_unavailable)" : CompareInventory(rows, walked, Discovered);
        var differences = ManifestDifferences(walked, Discovered).ToList();
        var details = differences.GroupBy(difference => (difference.Kind, difference.Source))
            .OrderBy(group => group.Key.Kind, StringComparer.Ordinal)
            .ThenBy(group => group.Key.Source, StringComparer.Ordinal)
            .Select(group => $" {group.Key.Kind}/{group.Key.Source}({group.Count()})=["
                + string.Join(",", group.Select(difference => difference.Detail)) + "]");

        return ($"seat-mod-source inventory={inventory} manifests discovered={Discovered.Count} walked={walked.Count}"
            + $" discovered_only={differences.Count(d => d.Kind == "discovered_only")}"
            + $" walked_only={differences.Count(d => d.Kind == "walked_only")}"
            + $" field_diffs={differences.Count(d => d.Kind == "field_diffs")}" + string.Concat(details))
            .ReplaceLineEndings(" ");
    }

    private static string CompareInventory(
        IReadOnlyList<SeatModListRow> rows, IReadOnlyList<SeatModManifest> walked, IReadOnlyList<SeatModManifest> discovered)
    {
        var production = SeatModInventory.Build(rows, walked, []);
        var candidate = SeatModInventory.Build(rows, discovered, []);
        var differences = new List<string>();
        var productionIds = production.Mods.Select(mod => mod.Id);
        var candidateIds = candidate.Mods.Select(mod => mod.Id);
        if (!productionIds.SequenceEqual(candidateIds, SeatModSelectionPlan.IdComparer)) differences.Add("mods/order");
        if (!production.Rows.SequenceEqual(candidate.Rows)) differences.Add("rows/order");

        var walkedById = production.Mods.ToDictionary(mod => mod.Id, SeatModSelectionPlan.IdComparer);
        var discoveredById = candidate.Mods.ToDictionary(mod => mod.Id, SeatModSelectionPlan.IdComparer);
        foreach (var id in productionIds.Union(candidateIds, SeatModSelectionPlan.IdComparer))
        {
            if (!walkedById.TryGetValue(id, out var disk)) differences.Add($"{id}/{discoveredById[id].Source}:discovered_only");
            else if (!discoveredById.TryGetValue(id, out var game)) differences.Add($"{id}/{disk.Source}:walked_only");
            else
            {
                var fields = ChangedFields(disk.Name, game.Name, disk.AffectsGameplay, game.AffectsGameplay,
                    disk.DependencyIds, game.DependencyIds);
                if (disk.Source != game.Source) fields.Add("source");
                if (fields.Count > 0) differences.Add($"{id}/{disk.Source}:{string.Join('+', fields)}");
            }
        }

        return differences.Count == 0 ? "ok" : $"diff({string.Join(',', differences)})";
    }

    private static IEnumerable<(string Kind, string Source, string Detail)> ManifestDifferences(
        IReadOnlyList<SeatModManifest> walked, IReadOnlyList<SeatModManifest> discovered)
    {
        var walkedByKey = walked.OrderBy(manifest => manifest.Path, StringComparer.Ordinal).ToLookup(ManifestKey);
        var discoveredByKey = discovered.ToLookup(ManifestKey);
        foreach (var key in discoveredByKey.Select(group => group.Key).Union(walkedByKey.Select(group => group.Key)))
        {
            var unmatchedDisk = new List<SeatModManifest>();
            var unmatchedGame = discoveredByKey[key].ToList();
            // The discovered list has no manifest filenames, so consume equal pairs before reporting differences.
            foreach (var disk in walkedByKey[key])
            {
                var matchIndex = unmatchedGame.FindIndex(game => ChangedFields(disk, game).Count == 0);
                if (matchIndex >= 0) unmatchedGame.RemoveAt(matchIndex);
                else unmatchedDisk.Add(disk);
            }

            var label = $"{key.Row.Id}@{key.Directory}";
            for (var i = 0; i < Math.Max(unmatchedDisk.Count, unmatchedGame.Count); i++)
            {
                if (i >= unmatchedDisk.Count) yield return ("discovered_only", key.Row.Source, label);
                else if (i >= unmatchedGame.Count) yield return ("walked_only", key.Row.Source, label);
                else
                {
                    var fields = ChangedFields(unmatchedDisk[i], unmatchedGame[i]);
                    yield return ("field_diffs", key.Row.Source, $"{label}:{string.Join('+', fields)}");
                }
            }
        }
    }

    private static (SeatModRowKey Row, string Directory) ManifestKey(SeatModManifest manifest)
        => (new SeatModRowKey(manifest.Id, manifest.Source ?? "unknown"), NormalizeDirectory(Path.GetDirectoryName(manifest.Path)!));

    private static string NormalizeDirectory(string directory) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    private static List<string> ChangedFields(SeatModManifest disk, SeatModManifest game)
        => ChangedFields(disk.Name, game.Name, disk.AffectsGameplay, game.AffectsGameplay, disk.DependencyIds, game.DependencyIds);

    private static List<string> ChangedFields(string? diskName, string? gameName, bool diskGameplay, bool gameGameplay,
        IReadOnlyList<string> diskDependencies, IReadOnlyList<string> gameDependencies)
    {
        var fields = new List<string>();
        if (diskName != gameName) fields.Add("name");
        if (diskGameplay != gameGameplay) fields.Add("affectsGameplay");
        if (!diskDependencies.SequenceEqual(gameDependencies, SeatModSelectionPlan.IdComparer)) fields.Add("dependencies");
        return fields;
    }
}
