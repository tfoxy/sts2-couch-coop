using System.IO;
using System.Text.Json;
using CouchCoop.Mod.Connections;

namespace CouchCoop.Mod.Session;

/// <summary>A mod the running game reports it loaded, as far as the inventory can use one.</summary>
/// <param name="Source">
/// The source as the reporter spells it. <see cref="SeatModInventory.NormalizeSource"/> maps it onto the
/// <c>mod_list</c> spelling; when it cannot, <paramref name="Path"/> is classified instead.
/// </param>
/// <param name="Path">The mod's own directory, which is where its manifest is.</param>
internal sealed record SeatLoadedMod(string Id, string? Source, string? Name, string? Path);

/// <summary>
/// The game's own account of which mods it loaded — an optional sharper input to <see cref="SeatModInventory"/>,
/// never a required one.
/// </summary>
/// <remarks>
/// Production uses <see cref="NoSeatLoadedMods"/>. What a live source adds is certainty about WHICH
/// copy's manifest applies when a mod's directory is known outright rather than searched for. Wire one with
/// <see cref="SeatModSelectionService.UseLoadedMods"/>.
/// </remarks>
internal interface ISeatLoadedModSource
{
    IReadOnlyList<SeatLoadedMod> ReadLoadedMods();
}

/// <summary>The default: match discovered manifests by the host rows and their sources.</summary>
internal sealed class NoSeatLoadedMods : ISeatLoadedModSource
{
    internal static NoSeatLoadedMods Instance { get; } = new();

    public IReadOnlyList<SeatLoadedMod> ReadLoadedMods() => [];
}

/// <summary>One mod manifest discovered by the game.</summary>
/// <param name="AffectsGameplay">
/// True unless the manifest says <c>"affects_gameplay": false</c> in so many words — and true as well when its
/// dependency list is present but unreadable.
/// </param>
/// <param name="Source">
/// The <c>mod_list</c> source, or <see langword="null"/> when unknown.
/// </param>
internal sealed record SeatModManifest(
    string Id,
    string? Name,
    bool AffectsGameplay,
    IReadOnlyList<string> DependencyIds,
    string Path,
    string? Source);

/// <summary>
/// The host's mods as seat selection sees them: one descriptor per id for the panel, and the (id, source) rows
/// behind them for the seat-side rewrite.
/// </summary>
internal sealed class SeatModInventorySnapshot
{
    internal static SeatModInventorySnapshot Empty { get; } = new([], []);

    internal SeatModInventorySnapshot(IReadOnlyList<SeatModDescriptor> mods, IReadOnlyList<SeatModRowKey> rows)
    {
        Mods = mods;
        Rows = rows;
    }

    /// <summary>One per id, in the host's <c>mod_list</c> order. Never <c>couchcoop</c>.</summary>
    public IReadOnlyList<SeatModDescriptor> Mods { get; }

    /// <summary>Every enabled row behind <see cref="Mods"/>, in <c>mod_list</c> order.</summary>
    public IReadOnlyList<SeatModRowKey> Rows { get; }

    /// <summary>
    /// Every row of every id in <paramref name="ids"/> — BOTH copies of a mod installed twice, because switching
    /// a mod off for seats means switching off whichever copy the seat would otherwise load.
    /// </summary>
    public IReadOnlyList<SeatModRowKey> RowsFor(IEnumerable<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = new HashSet<string>(ids, SeatModSelectionPlan.IdComparer);
        return [.. Rows.Where(row => wanted.Contains(row.Id))];
    }
}

/// <summary>
/// Which mods this host has, whether each declares itself able to change gameplay, and what each depends on —
/// the input <see cref="SeatModSelectionPlan"/> decides over.
/// </summary>
/// <remarks>
/// <para>
/// THE ROWS come from the host's own <c>mod_list</c>, because that is what the seat-side rewrite keys by: a mod
/// the list does not name is not one a seat can be told to skip. Only rows the host has ENABLED count — a mod
/// the host itself does not run is not the host's to take away from a seat, and is already off in the copy
/// the seat is seeded with. <c>couchcoop</c> is excluded outright: it declares no gameplay effect and has no
/// dependents, so the rule would otherwise offer to switch off the mod that makes a seat a seat. Its rows stay
/// governed by the copy pin alone (<see cref="HeadlessSeatModSelection"/>).
/// </para>
/// <para>
/// The inventory uses the manifest of every mod the game discovered, wherever the game found it.
/// </para>
/// <para>
/// A row without a matching manifest is treated as gameplay-affecting. Several manifests for one row,
/// or one mod installed from two sources, produce one descriptor with the combined gameplay flag and
/// dependencies.
/// </para>
/// </remarks>
internal static class SeatModInventory
{
    /// <summary>
    /// The <c>mod_list</c> spelling of a source a live reporter gave as <paramref name="reported"/>, falling back
    /// to classifying <paramref name="path"/> by shape. <see langword="null"/> when neither says.
    /// </summary>
    /// <remarks>
    /// The one place two spellings of the same two sources are reconciled: <c>settings.save</c> writes
    /// <c>mods_directory</c> / <c>steam_workshop</c>, while a live read of the game's loaded mods names the same
    /// values the way the code does (<c>ModsDirectory</c> / <c>SteamWorkshop</c>). Compared with separators
    /// removed and case ignored, so either spelling lands on the same row.
    /// </remarks>
    internal static string? NormalizeSource(string? reported, string? path)
    {
        if (!string.IsNullOrWhiteSpace(reported))
        {
            var squashed = reported.Replace("_", string.Empty, StringComparison.Ordinal)
                .Replace("-", string.Empty, StringComparison.Ordinal)
                .Replace(" ", string.Empty, StringComparison.Ordinal);
            if (string.Equals(squashed, "modsdirectory", StringComparison.OrdinalIgnoreCase))
                return CouchCoopModBuildIdentity.LocalModSource;
            if (string.Equals(squashed, "steamworkshop", StringComparison.OrdinalIgnoreCase))
                return CouchCoopModBuildIdentity.WorkshopModSource;
        }

        return CouchCoopModBuildIdentity.ModSourceOf(path);
    }

    /// <summary>
    /// Rows × manifests → descriptors. <paramref name="loaded"/> may be empty, and is by default.
    /// </summary>
    internal static SeatModInventorySnapshot Build(
        IReadOnlyList<SeatModListRow> hostRows,
        IReadOnlyList<SeatModManifest> manifests,
        IReadOnlyList<SeatLoadedMod> loaded)
    {
        ArgumentNullException.ThrowIfNull(hostRows);
        ArgumentNullException.ThrowIfNull(manifests);
        ArgumentNullException.ThrowIfNull(loaded);

        var enabled = new List<SeatModListRow>();
        var seenRows = new HashSet<SeatModRowKey>();
        foreach (var row in hostRows)
        {
            if (!row.IsEnabled || HeadlessSeatModSelection.IsCouchCoop(row.Id)) continue;
            if (seenRows.Add(row.Key)) enabled.Add(row);
        }

        // Stable, so the first manifest name is consistent across reads.
        var orderedManifests = manifests.OrderBy(m => m.Path, StringComparer.Ordinal).ToList();

        var mods = new List<SeatModDescriptor>();
        var rows = new List<SeatModRowKey>();
        foreach (var group in enabled.GroupBy(row => row.Id, SeatModSelectionPlan.IdComparer))
        {
            var copies = group.ToList();
            var affectsGameplay = false;
            var dependencies = new List<string>();
            var seenDependencies = new HashSet<string>(SeatModSelectionPlan.IdComparer) { group.Key };
            string? manifestName = null;
            string? loadedName = null;
            string? loadedSource = null;

            foreach (var row in copies)
            {
                rows.Add(row.Key);
                var live = LoadedMatch(row, loaded, copies.Count);
                if (live is not null)
                {
                    loadedName ??= string.IsNullOrWhiteSpace(live.Name) ? null : live.Name.Trim();
                    loadedSource ??= row.Source;
                }

                var found = ManifestsFor(row, live, orderedManifests);
                if (found.Count == 0)
                {
                    // FAIL SAFE: a copy nobody can vouch for is a copy that may change gameplay.
                    affectsGameplay = true;
                    continue;
                }

                foreach (var manifest in found)
                {
                    affectsGameplay |= manifest.AffectsGameplay;
                    manifestName ??= manifest.Name;
                    foreach (var dependency in manifest.DependencyIds)
                    {
                        if (seenDependencies.Add(dependency)) dependencies.Add(dependency);
                    }
                }
            }

            var first = copies[0];
            mods.Add(new SeatModDescriptor(
                first.Id,
                // The copy the game says it loaded, when it says; otherwise the list's first.
                loadedSource ?? first.Source,
                loadedName ?? manifestName ?? first.Id,
                affectsGameplay,
                dependencies));
        }

        return new SeatModInventorySnapshot(mods, rows);
    }

    /// <summary>
    /// The mod list to read the host's rows from, out of every profile's: the most recently written one that has
    /// a usable list, ties going to the earlier candidate (steam profiles are offered first).
    /// </summary>
    /// <remarks>
    /// MOST RECENTLY WRITTEN, because the game rewrites the running profile's list from the mods it discovered
    /// every time it starts — so while the host is running, the newest file IS the running profile's, and any
    /// other profile (a second Steam account, the offline <c>default/</c> one) describes a mod set from whenever
    /// that profile last ran. A union across profiles would offer mods the host is not running; picking by
    /// directory kind would pick the offline profile on the day Steam fails to start.
    /// </remarks>
    internal static IReadOnlyList<SeatModListRow>? PickHostRows(
        IEnumerable<(IReadOnlyList<SeatModListRow>? Rows, DateTime WrittenUtc)> profiles)
    {
        IReadOnlyList<SeatModListRow>? best = null;
        var bestWritten = DateTime.MinValue;
        foreach (var (rows, written) in profiles)
        {
            if (rows is null) continue;
            if (best is null || written > bestWritten)
            {
                best = rows;
                bestWritten = written;
            }
        }

        return best;
    }

    /// <summary>Read the inventory once both startup inputs are available.</summary>
    internal static SeatModInventorySnapshot? Read(
        IReadOnlyList<SeatModListRow>? hostRows,
        IReadOnlyList<SeatModManifest>? discovered,
        ISeatLoadedModSource loadedSource)
    {
        if (hostRows is null || discovered is null) return null;

        IReadOnlyList<SeatLoadedMod> loaded;
        try
        {
            loaded = loadedSource.ReadLoadedMods() ?? [];
        }
        catch (Exception exception)
        {
            CouchCoopLog.Stderr($"seat mod inventory: loaded-mod read failed: {exception.GetType().Name}: {exception.Message}");
            loaded = [];
        }

        return Build(hostRows, discovered, loaded);
    }

    /// <summary>The host's rows, from the profile <see cref="PickHostRows"/> chooses.</summary>
    internal static IReadOnlyList<SeatModListRow>? ReadHostRows(string hostUserDir)
    {
        var candidates = new List<(IReadOnlyList<SeatModListRow>? Rows, DateTime WrittenUtc)>();
        try
        {
            foreach (var settings in SeatModList.ProfileSettingsFiles(hostUserDir))
            {
                try
                {
                    candidates.Add((SeatModList.ReadRows(File.ReadAllText(settings), out _), File.GetLastWriteTimeUtc(settings)));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
                {
                    // One unreadable profile is not a reason to ignore the others.
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return PickHostRows(candidates);
    }

    private static SeatLoadedMod? LoadedMatch(SeatModListRow row, IReadOnlyList<SeatLoadedMod> loaded, int copies)
    {
        foreach (var mod in loaded)
        {
            if (!SeatModSelectionPlan.IdComparer.Equals(mod.Id, row.Id)) continue;
            var source = NormalizeSource(mod.Source, mod.Path);
            if (string.Equals(source, row.Source, StringComparison.Ordinal)) return mod;
            // A reporter whose source cannot be placed still identifies the mod when there is only one copy.
            if (source is null && copies == 1) return mod;
        }

        return null;
    }

    // Which manifests describe this row: the ones inside the directory the game says it loaded the copy from,
    // when it says; otherwise the ones whose location has the row's source shape; otherwise any whose location
    // has neither shape. A manifest from the OTHER source is never borrowed — two copies of a mod can be two
    // versions, and one version's declaration says nothing about the other's.
    private static List<SeatModManifest> ManifestsFor(
        SeatModListRow row,
        SeatLoadedMod? live,
        IReadOnlyList<SeatModManifest> manifests)
    {
        var byId = manifests.Where(m => SeatModSelectionPlan.IdComparer.Equals(m.Id, row.Id)).ToList();
        if (live?.Path is { Length: > 0 } liveDirectory)
        {
            var inside = byId.Where(m => IsUnder(m.Path, liveDirectory)).ToList();
            if (inside.Count > 0) return inside;
        }

        var sameSource = byId.Where(m => string.Equals(m.Source, row.Source, StringComparison.Ordinal)).ToList();
        return sameSource.Count > 0 ? sameSource : [.. byId.Where(m => m.Source is null)];
    }

    // Case-insensitive, because the platform this matters most on (Windows) compares paths that way, and on the
    // others a false match needs two mod directories differing only in case.
    private static bool IsUnder(string path, string directory)
    {
        var trimmed = directory.TrimEnd('/', '\\');
        return path.Length > trimmed.Length
            && path.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase)
            && path[trimmed.Length] is '/' or '\\';
    }
}
