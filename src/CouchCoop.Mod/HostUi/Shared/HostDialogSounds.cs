using CouchCoop.Mod.Session;
using MegaCrit.Sts2.Core.Commands;

namespace CouchCoop.Mod.HostUi.Shared;

/// <summary>The sounds that the game's own buttons make, for the parts the dialog draws itself.</summary>
internal static class HostDialogSounds
{
    internal static void Play(string kind)
    {
        try
        {
            SfxCmd.Play(kind == "press" ? "event:/sfx/ui/clicks/ui_click" : "event:/sfx/ui/clicks/ui_hover");
        }
        catch (Exception exception)
        {
            CouchCoopLog.Stderr($"host-dialog sound skipped detail={exception.GetType().Name}: {exception.Message}");
        }
    }
}
