namespace CouchCoop.Mod.Server;

internal static class CouchCoopStreamPreload
{
    // Keep in the same order as PREFETCH_FIRST, PREFETCH_ATLASES, PREFETCH_IMAGES in frontend/src/mirror/imagePrefetch.ts.
    private static readonly string[] PriorityPaths =
    [
        "res://images/monsters/the_adversary_placeholder.png",
        "res://images/atlases/ui_atlas_0.png",
        "res://images/atlases/ui_atlas_1.png",
        "res://images/atlases/compressed_0.png",
        "res://images/atlases/ui_atlas.png",
        "res://images/atlases/compressed_atlas.png",
        "res://images/atlases/card_atlas_0.png",
        "res://images/atlases/card_atlas_1.png",
        "res://images/atlases/card_atlas_2.png",
        "res://images/atlases/relic_atlas.png",
        "res://images/atlases/potion_atlas.png",
        "res://images/atlases/intent_atlas.png",
        "res://images/atlases/power_atlas.png",
        "res://images/atlases/relic_outline_atlas.png",
        "res://images/atlases/potion_outline_atlas.png",
        "res://images/ui/combat/targeting_arrow_head.png",
        "res://images/ui/combat/targeting_arrow_segment.png",
    ];

    internal static string BuildHintPaths(IReadOnlyList<string>? manifest) => string.Join(',', PriorityPaths.Where(path =>
        manifest is null || !path.StartsWith(CouchCoopAtlasManifest.AtlasDirectory, StringComparison.Ordinal)
        || manifest.Contains(path, StringComparer.Ordinal)));
}
