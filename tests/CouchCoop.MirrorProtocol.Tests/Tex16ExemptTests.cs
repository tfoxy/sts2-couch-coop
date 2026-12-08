using CouchCoop.MirrorProtocol.SceneModel;

namespace CouchCoop.MirrorProtocol.Tests;

internal static class Tex16ExemptTests
{
    // A float `.exr` source page is exempt from 16-bit packing (stays RGBA8); ordinary art still packs. The
    // predicate ignores any `?query` and is case-insensitive; null/empty and non-.exr are not exempt.
    public static void Run()
    {
        Check.That(Tex16Exempt.IsFloatSourcePage("/res/images/packed/card_template/card_frame_sdf.exr"),
            "card_frame_sdf.exr request url ⇒ exempt (stays Rgba8)");
        Check.That(Tex16Exempt.IsFloatSourcePage("res://images/packed/card_template/card_frame_sdf.exr"),
            "res:// .exr source path ⇒ exempt");
        Check.That(Tex16Exempt.IsFloatSourcePage("/res/x.exr?fmt=astc"), ".exr with query string ⇒ exempt (query ignored)");
        Check.That(Tex16Exempt.IsFloatSourcePage("/res/x.EXR"), ".EXR (case-insensitive) ⇒ exempt");
        Check.That(!Tex16Exempt.IsFloatSourcePage("/res/images/atlas/cards_0.png"), "normal .png art ⇒ NOT exempt (still packs)");
        Check.That(!Tex16Exempt.IsFloatSourcePage("/res/frame.webp"), ".webp art ⇒ NOT exempt");
        Check.That(!Tex16Exempt.IsFloatSourcePage("/res/exr_named.png"), "'.exr' only in stem ⇒ NOT exempt");
        Check.That(!Tex16Exempt.IsFloatSourcePage(null), "null ⇒ NOT exempt");
        Check.That(!Tex16Exempt.IsFloatSourcePage(""), "empty ⇒ NOT exempt");
    }
}
