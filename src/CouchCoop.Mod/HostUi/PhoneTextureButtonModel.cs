using System.Globalization;
using CouchCoop.Mod.Localization;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.HostUi;

internal readonly record struct PhoneTextureButtonModel(CouchCoopText? Status, CouchCoopText? Action)
{
    internal bool Visible => Status.HasValue || Action.HasValue;

    internal static PhoneTextureButtonModel For(
        bool streamAvailable, PhoneTexturePrepareActivity? active,
        CouchCoopPhoneTextureManifest? current, bool hasOlderPreparation, bool failed)
    {
        if (!streamAvailable) return default;
        if (active is { Cancelling: true }) return new(Text("cancelling"), null);
        if (active is not null)
        {
            var status = active.Progress is { } progress
                ? CouchCoopText.Create("couchcoop_phone_textures_progress",
                    ("completed", Number(progress.Completed)), ("total", Number(progress.Total)))
                : Text("starting");
            return new(status, Text("cancel"));
        }
        if (failed) return new(null, Text("retry"));
        if (current is { Finished: true }) return new(null, Text("ready"));
        if (current is { Failures: > 0 }) return new(null, Text("retry"));
        if (!hasOlderPreparation) return new(null, Text("prepare"));

        // A prior manifest describes a different version or mod selection. Only this selection's
        // sweep can determine its texture total and which resources hit the shared cache.
        var update = current is { } partial && partial.Total > partial.Completed
            ? CouchCoopText.Create("couchcoop_phone_textures_remaining",
                ("count", Number(partial.Total - partial.Completed)))
            : Text("new");
        return new(null, update);
    }

    private static CouchCoopText Text(string suffix) => CouchCoopText.Create("couchcoop_phone_textures_" + suffix);
    private static string Number(int count) => count.ToString("N0", CultureInfo.CurrentCulture);
}
