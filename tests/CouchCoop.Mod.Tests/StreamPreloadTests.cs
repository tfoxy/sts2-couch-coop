using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Tests;

internal static class StreamPreloadTests
{
    public const string Verb = "stream-preload";

    private const string Creature = "res://images/monsters/the_adversary_placeholder.png";
    private const string UiPage = "res://images/atlases/ui_atlas_0.png";
    private const string RelicPage = "res://images/atlases/relic_atlas.png";
    private const string ArrowHead = "res://images/ui/combat/targeting_arrow_head.png";
    private const string ArrowSegment = "res://images/ui/combat/targeting_arrow_segment.png";
    private const string RemovedPage = "res://images/atlases/card_atlas_2.png";

    private static readonly string[] ExpectedPaths =
    [
        Creature,
        UiPage,
        "res://images/atlases/ui_atlas_1.png",
        "res://images/atlases/compressed_0.png",
        "res://images/atlases/ui_atlas.png",
        "res://images/atlases/compressed_atlas.png",
        "res://images/atlases/card_atlas_0.png",
        "res://images/atlases/card_atlas_1.png",
        RemovedPage,
        RelicPage,
        "res://images/atlases/potion_atlas.png",
        "res://images/atlases/intent_atlas.png",
        "res://images/atlases/power_atlas.png",
        "res://images/atlases/relic_outline_atlas.png",
        "res://images/atlases/potion_outline_atlas.png",
        ArrowHead,
        ArrowSegment,
    ];

    public static void Run()
    {
        var repackedManifest = CouchCoopAtlasManifest.PagesFromEntries(ExpectedPaths
            .Where(path => path.StartsWith(CouchCoopAtlasManifest.AtlasDirectory, StringComparison.Ordinal) && path != RemovedPage)
            .Select(path => path[CouchCoopAtlasManifest.AtlasDirectory.Length..] + ".import"));
        var repackedPaths = string.Join(',', ExpectedPaths.Where(path => path != RemovedPage));

        Assert(CouchCoopStreamPreload.BuildHintPaths(null) == string.Join(',', ExpectedPaths),
            "an unknown manifest keeps the entire list in priority order");
        Assert(CouchCoopStreamPreload.BuildHintPaths([]) == string.Join(',', Creature, ArrowHead, ArrowSegment),
            "an empty manifest only drops paths inside the atlas directory");
        Assert(CouchCoopStreamPreload.BuildHintPaths([RelicPage, "res://images/atlases/other.png", UiPage])
                == string.Join(',', Creature, UiPage, RelicPage, ArrowHead, ArrowSegment),
            "a partial manifest keeps only listed atlas paths in prefetch priority order");
        const string SingleUi = "res://images/atlases/ui_atlas.png";
        const string SingleCompressed = "res://images/atlases/compressed_atlas.png";
        const string Card0 = "res://images/atlases/card_atlas_0.png";
        Assert(CouchCoopStreamPreload.BuildHintPaths([Card0, SingleCompressed, SingleUi])
                == string.Join(',', Creature, SingleUi, SingleCompressed, Card0, ArrowHead, ArrowSegment),
            "a build with single-page chrome atlases preloads them in the chrome's slot, ahead of the cards");
        Assert(CouchCoopStreamPreload.BuildHintPaths(repackedManifest) == repackedPaths,
            "the repacked manifest drops only card_atlas_2");

        Assert(StreamingSeatLaunch.PreloadEnvironmentVariable == "COUCHCOOP_RENDER_STREAM_PRELOAD", "the switch's variable");
        foreach (var value in new[] { null, " ", " ON ", "1", "TrUe" })
            Assert(StreamingSeatLaunch.ParsePreload(value, out var warning) && warning is null, $"'{value}' enables preload silently");
        foreach (var value in new[] { " OFF ", "0", "FaLsE" })
            Assert(!StreamingSeatLaunch.ParsePreload(value, out var warning) && warning is null, $"'{value}' disables preload silently");
        Assert(StreamingSeatLaunch.ParsePreload("maybe", out var junkWarning)
            && junkWarning is not null && junkWarning.Contains(StreamingSeatLaunch.PreloadEnvironmentVariable)
            && junkWarning.Contains("maybe"), "an unrecognized value enables preload with a warning");

        var previous = CouchCoopAtlasManifest.Pages;
        CouchCoopAtlasManifest.SetPagesForTest(repackedManifest);
        try
        {
            var config = new StreamingSeatLaunch.Config("/capture/extension", "/capture/calibration");
            var disabled = config with { Preload = StreamingSeatLaunch.ParsePreload("off", out _) };
            var seat = StreamingSeatLaunch.Environment(config, 13366, "/seat/evidence", []);
            var host = StreamingSeatLaunch.HostEnvironment(config, "/host/evidence", []);
            var seatOff = StreamingSeatLaunch.Environment(disabled, 13366, "/seat/evidence", []);
            var hostOff = StreamingSeatLaunch.HostEnvironment(disabled, "/host/evidence", []);
            foreach (var env in new[] { seat, host })
                Assert(env["GRC_RESOURCE_HINTS"] == "integrator" && env["GRC_RESOURCE_HINT_PATHS"] == repackedPaths,
                    "default capture hints use the filtered manifest");
            foreach (var env in new[] { seatOff, hostOff })
                Assert(env["GRC_RESOURCE_HINTS"] == "off" && !env.ContainsKey("GRC_RESOURCE_HINT_PATHS"),
                    "disabled capture hints omit the path list");
        }
        finally
        {
            CouchCoopAtlasManifest.SetPagesForTest(previous);
        }

        Console.WriteLine("stream preload: 19 assertions passed.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
