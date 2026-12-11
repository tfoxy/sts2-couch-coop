using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Session;

internal static class GameSeatLoadedModsTests
{
    private const string Workshop = CouchCoopModBuildIdentity.WorkshopModSource;
    private const string Local = CouchCoopModBuildIdentity.LocalModSource;

    internal static void Run()
    {
        MapsEverySourceAndLoadState();
        TakesAReadOnlyCopyOfManifestFields();
        DiscoveredViewPreservesDescriptorNameAndSource();
        Console.WriteLine("GameSeatLoadedModsTests: 3 cases passed (18 source/state combinations)");
    }

    private static void MapsEverySourceAndLoadState()
    {
        (string Input, string? Expected)[] sources = [("None", null), ("ModsDirectory", Local), ("SteamWorkshop", Workshop)];
        (string Input, bool Discovered, bool Loaded)[] states =
        [
            ("None", true, false), ("Loaded", true, true), ("Failed", true, false), ("Disabled", true, false),
            ("DisabledDuplicate", true, false), ("AddedAtRuntime", false, false),
        ];
        var directory = Path.Combine(Path.GetTempPath(), "seatmod-unknown-source");
        foreach (var source in sources)
        foreach (var state in states)
        {
            ISeatLoadedModSource loadedSource = GameSeatLoadedMods.Map(
                [new GameSeatModInput("example", null, source.Input, directory, state.Input, true)]);
            var snapshot = (GameSeatLoadedMods)loadedSource;
            var label = $"{source.Input}/{state.Input}";
            Assert(snapshot.Discovered.Count == (state.Discovered ? 1 : 0), $"{label} discovered membership");
            Assert(loadedSource.ReadLoadedMods().Count == (state.Loaded ? 1 : 0), $"{label} loaded membership");
            if (state.Discovered) Assert(snapshot.Discovered.Single().Source == source.Expected, $"{label} manifest source");
            if (state.Loaded) Assert(loadedSource.ReadLoadedMods().Single().Source == source.Expected, $"{label} loaded source");
        }
    }

    private static void TakesAReadOnlyCopyOfManifestFields()
    {
        var directory = Path.Combine(Path.GetTempPath(), "seatmod-fields");
        var dependencies = new string?[] { " Library ", null };
        var snapshot = GameSeatLoadedMods.Map(
        [
            new(" visual ", "  Visual Tool  ", "ModsDirectory", Path.Combine(directory, ".") + Path.DirectorySeparatorChar,
                "Loaded", false, dependencies),
            new("unnamed", "  ", "ModsDirectory", directory, "Disabled", false),
            new(null, null, "ModsDirectory", directory, "Failed", true),
        ]);

        dependencies[0] = "replaced";
        var manifest = snapshot.Discovered[0];
        Assert(snapshot.Discovered.Count == 2, "entries without manifest ids are skipped");
        Assert(manifest.Id == "visual" && manifest.Name == "Visual Tool", "id and name are trimmed");
        Assert(snapshot.Discovered[1].Name is null, "whitespace names map to null");
        Assert(manifest.DependencyIds.SequenceEqual(["Library"]) && manifest.AffectsGameplay,
            "the copied dependencies are trimmed and unreadable entries fail safe");
        Assert(snapshot.Loaded.Single() == new SeatLoadedMod("visual", Local, "Visual Tool", directory),
            "loaded records retain the normalized mod directory");
        Assert(Path.GetDirectoryName(manifest.Path) == directory, "the synthetic manifest path is inside the mod directory");
    }

    private static void DiscoveredViewPreservesDescriptorNameAndSource()
    {
        SeatModListRow[] rows =
        [
            new("Dual", Workshop, true),
            new("Dual", Local, true),
            new("Disabled", Workshop, false),
        ];
        var game = GameSeatLoadedMods.Map(
        [
            new("Dual", "Workshop Dual", "SteamWorkshop", "/workshop/1", "DisabledDuplicate", false),
            new("Dual", "Local Dual", "ModsDirectory", "/install/mods/Dual", "Loaded", false),
            new("Disabled", null, "SteamWorkshop", "/workshop/2", "Disabled", false),
        ]);
        var production = SeatModInventory.Read(rows, game.Discovered, NoSeatLoadedMods.Instance)!;
        var alternate = SeatModInventory.Read(rows, game.Discovered, game)!;

        var dual = production.Mods.Single();
        Assert(dual.Source == Workshop && dual.Name == "Workshop Dual",
            "the discovered view uses the host's first row and its manifest name");
        Assert(alternate.Mods.Single().Source == Local && alternate.Mods.Single().Name == "Local Dual",
            "an explicit loaded-mod source can identify the copy the game loaded");
        Assert(production.RowsFor(["Dual"]).SequenceEqual([new SeatModRowKey("Dual", Workshop), new SeatModRowKey("Dual", Local)]),
            "both copies remain enabled in the host's inventory");
    }

    private static void Assert(bool condition, string label)
    {
        if (!condition) throw new Exception($"GameSeatLoadedModsTests failed: {label}");
    }
}
