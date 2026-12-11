using System.Text.Json;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Session;

internal static class SeatModSourceParityTests
{
    private const string Workshop = CouchCoopModBuildIdentity.WorkshopModSource;
    private const string Local = CouchCoopModBuildIdentity.LocalModSource;

    internal static void Run()
    {
        MapsEverySourceAndLoadState();
        TakesAReadOnlyCopyOfManifestFields();
        MatchesDiskWithBothSnapshotViewsPopulated();
        UnsubscribedWorkshopItemOnlyChangesManifestVerdict();
        MatchesSameKeyManifestsByFieldsBeforeOrder();
        NamesTheManifestAndInventoryFieldThatDiffers();
        GroupsWorkshopModsMissingFromTheWalk();
        Console.WriteLine("SeatModSourceParityTests: 7 cases passed (18 source/state combinations)");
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
        Assert(manifest.Id == "visual" && manifest.Name == "Visual Tool", "id and name match the disk parser's trimming");
        Assert(snapshot.Discovered[1].Name is null, "whitespace names map to null");
        Assert(manifest.DependencyIds.SequenceEqual(["Library"]) && manifest.AffectsGameplay,
            "the copied dependencies are trimmed and unreadable entries fail safe");
        Assert(snapshot.Loaded.Single() == new SeatLoadedMod("visual", Local, "Visual Tool", directory),
            "loaded records retain the normalized mod directory");
        Assert(Path.GetDirectoryName(manifest.Path) == directory, "the synthetic manifest path is inside the mod directory");
    }

    private static void MatchesDiskWithBothSnapshotViewsPopulated()
    {
        using var fixture = new Fixture();
        var snapshot = GameSeatLoadedMods.Map(fixture.GameMods);
        var line = snapshot.DescribeParity(fixture.Roots);
        Assert(line == "seat-mod-source inventory=ok manifests discovered=7 walked=7 discovered_only=0 walked_only=0 field_diffs=0", line);

        var rows = SeatModInventory.ReadHostRows(fixture.Roots.HostUserDir!)!;
        var alternate = SeatModInventory.Build(rows, snapshot.Discovered, snapshot.ReadLoadedMods());
        var visual = alternate.Mods.Single(mod => mod.Id == "Visual");
        Assert(visual.Name == "Visual Tool" && !visual.AffectsGameplay && visual.DependencyIds.SequenceEqual(["Bridge"]),
            "a loaded directory selects its own manifest when two Workshop items share the id");
        var production = SeatModInventory.Read(fixture.Roots, NoSeatLoadedMods.Instance)!;
        Assert(production.Mods.Single(mod => mod.Id == "Visual").AffectsGameplay,
            "the disk inventory combines both Workshop items");
        Assert(production.Mods.Single(mod => mod.Id == "Dual").Source == Workshop
            && alternate.Mods.Single(mod => mod.Id == "Dual").Source == Local,
            "the parity verdict uses the production row order even when the loaded copy comes from the other source");
        Assert(production.RowsFor(["Dual"]).SequenceEqual([new SeatModRowKey("Dual", Workshop), new SeatModRowKey("Dual", Local)]),
            "both copies remain enabled in the fixture's inventory");
        Assert(production.Mods.All(mod => mod.Id != "Disabled"), "the disabled manifest is discovered and outside the inventory");
    }

    private static void UnsubscribedWorkshopItemOnlyChangesManifestVerdict()
    {
        using var fixture = new Fixture();
        var unsubscribed = Path.Combine(fixture.Content, "105");
        fixture.WriteManifest(unsubscribed, "Disabled", null, false);
        var line = GameSeatLoadedMods.Map(fixture.GameMods).DescribeParity(fixture.Roots);
        Assert(line.StartsWith("seat-mod-source inventory=ok manifests discovered=7 walked=8 discovered_only=0 walked_only=1 field_diffs=0",
            StringComparison.Ordinal), line);
        Assert(line.EndsWith($"walked_only/{Workshop}(1)=[Disabled@{unsubscribed}]", StringComparison.Ordinal), line);
    }

    private static void MatchesSameKeyManifestsByFieldsBeforeOrder()
    {
        using var fixture = new Fixture();
        var directory = Path.Combine(fixture.Content, "104");
        File.WriteAllText(Path.Combine(directory, "A.json"), """
            {"id":"Disabled","affects_gameplay":true,"dependencies":[{"id":"Lib"}]}
            """);
        var firstOnDisk = fixture.GameMods.Single(mod => mod.Id == "Disabled") with
        {
            AffectsGameplay = true,
            DependencyIds = ["Lib"],
        };
        var reversed = GameSeatLoadedMods.Map(fixture.GameMods.Append(firstOnDisk)).DescribeParity(fixture.Roots);
        var extraWalked = GameSeatLoadedMods.Map(fixture.GameMods).DescribeParity(fixture.Roots);

        Assert(reversed == "seat-mod-source inventory=ok manifests discovered=8 walked=8 discovered_only=0 walked_only=0 field_diffs=0"
            && extraWalked == "seat-mod-source inventory=ok manifests discovered=7 walked=8 discovered_only=0 walked_only=1 field_diffs=0"
                + $" walked_only/{Workshop}(1)=[Disabled@{directory}]", $"{reversed}\n{extraWalked}");
    }

    private static void NamesTheManifestAndInventoryFieldThatDiffers()
    {
        using var fixture = new Fixture();
        fixture.WriteManifest(Path.Combine(fixture.Mods, "LocalTool"), "LocalTool", null, true);
        var line = GameSeatLoadedMods.Map(fixture.GameMods).DescribeParity(fixture.Roots);
        Assert(line.StartsWith($"seat-mod-source inventory=diff(LocalTool/{Local}:affectsGameplay)", StringComparison.Ordinal), line);
        Assert(line.Contains($"discovered_only=0 walked_only=0 field_diffs=1 field_diffs/{Local}(1)=[localtool@",
            StringComparison.Ordinal) && line.EndsWith(":affectsGameplay]", StringComparison.Ordinal), line);
    }

    private static void GroupsWorkshopModsMissingFromTheWalk()
    {
        using var fixture = new Fixture();
        var line = GameSeatLoadedMods.Map(fixture.GameMods).DescribeParity(fixture.Roots with { WorkshopContentDirs = [] });
        Assert(line.StartsWith("seat-mod-source inventory=diff(", StringComparison.Ordinal), line);
        Assert(line.Contains($"discovered=7 walked=2 discovered_only=5 walked_only=0 field_diffs=0 discovered_only/{Workshop}(5)=[",
            StringComparison.Ordinal), line);
        Assert(line.Split("Visual@", StringSplitOptions.None).Length == 3, "both Workshop paths with the same id are reported");
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "couchcoop-seat-mod-source-" + Guid.NewGuid().ToString("N"));

        internal Fixture()
        {
            Content = Path.Combine(_directory, "steamapps", "workshop", "content", "9000");
            Mods = Path.Combine(_directory, "install", "mods");
            var userDir = Path.Combine(_directory, "user");
            Roots = new SeatModInventoryRoots(userDir, [Content], [Mods]);
            GameMods =
            [
                Add(Path.Combine(Content, "101", "Visual"), "Visual", "Visual Tool", "Loaded", Workshop, false, "Bridge"),
                Add(Path.Combine(Content, "101", "Visual"), "Bridge", null, "Loaded", Workshop, false),
                Add(Path.Combine(Content, "102", "Visual"), "Visual", "Duplicate Visual", "DisabledDuplicate", Workshop, true, "Extra"),
                Add(Path.Combine(Content, "103"), "Dual", "Workshop Dual", "DisabledDuplicate", Workshop, false, "Bridge"),
                Add(Path.Combine(Content, "104"), "Disabled", null, "Disabled", Workshop, false),
                Add(Path.Combine(Mods, "Dual"), "Dual", "Local Dual", "Loaded", Local, false),
                Add(Path.Combine(Mods, "LocalTool"), "LocalTool", null, "Loaded", Local, false) with { Id = "localtool" },
            ];
            Directory.CreateDirectory(Path.Combine(userDir, "steam", "1"));
            File.WriteAllText(Path.Combine(userDir, "steam", "1", "settings.save"), """
                {"mod_settings":{"mod_list":[
                  {"id":"Visual","source":"steam_workshop","is_enabled":true},
                  {"id":"LocalTool","source":"mods_directory","is_enabled":true},
                  {"id":"Dual","source":"steam_workshop","is_enabled":true},
                  {"id":"Dual","source":"mods_directory","is_enabled":true},
                  {"id":"Bridge","source":"steam_workshop","is_enabled":true},
                  {"id":"Disabled","source":"steam_workshop","is_enabled":false}
                ]}}
                """);
        }

        internal string Content { get; }
        internal string Mods { get; }
        internal SeatModInventoryRoots Roots { get; }
        internal IReadOnlyList<GameSeatModInput> GameMods { get; }

        private GameSeatModInput Add(string directory, string id, string? name, string state, string source, bool affectsGameplay,
            params string[] dependencies)
        {
            WriteManifest(directory, id, name, affectsGameplay, dependencies);
            var reportedSource = source == Workshop ? "SteamWorkshop" : "ModsDirectory";
            return new GameSeatModInput(id, name, reportedSource, directory + Path.DirectorySeparatorChar, state, affectsGameplay, dependencies);
        }

        internal void WriteManifest(string directory, string id, string? name, bool affectsGameplay, params string[] dependencies)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, id + ".json"), JsonSerializer.Serialize(new
            {
                id,
                name,
                affects_gameplay = affectsGameplay,
                dependencies = dependencies.Select(dependency => new { id = dependency }),
            }));
        }

        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }

    private static void Assert(bool condition, string label)
    {
        if (!condition) throw new Exception($"SeatModSourceParityTests failed: {label}");
    }
}
