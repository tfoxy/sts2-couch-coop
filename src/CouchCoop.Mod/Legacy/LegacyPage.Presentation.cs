using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Legacy;

internal sealed partial class LegacyPage
{
    // Legacy pages use the game's shaders. The presentation host fences releases by the
    // page's current owner; a repeated request for the same page retains its claim.
    internal static void RegisterPresentation(RenderStreamSwap swap, SessionRenderer owners)
    {
        swap.AdmitPageDemand = (page, stream, prior) =>
        {
            if (SessionRenderer.IsSessionPage(page)) return true;
            if (stream == true && !owners.ClaimLegacy(page)) return false;
            if (stream != true && prior == true) owners.ReleaseLegacy(page);
            return true;
        };
        swap.ReleasePageDemand = page =>
        {
            if (!SessionRenderer.IsSessionPage(page)) owners.ReleaseLegacy(page);
        };
    }
}
