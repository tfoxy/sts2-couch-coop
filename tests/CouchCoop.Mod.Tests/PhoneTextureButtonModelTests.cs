using System.Globalization;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Session;

internal static class PhoneTextureButtonModelTests
{
    private static int _checks;

    internal static void Run()
    {
        _checks = 0;
        var timestamp = DateTimeOffset.UtcNow;
        var partial = new CouchCoopPhoneTextureManifest(2950, new() { ["cache-hit"] = 812 }, false, timestamp, "astc");
        var ready = partial with { Total = 812, Finished = true };
        var failed = partial with { Counts = new() { ["store-failed"] = 1 } };
        var active = new PhoneTexturePrepareActivity(false, partial);

        foreach (var activity in new PhoneTexturePrepareActivity?[] { null, active })
        {
            var unavailable = PhoneTextureButtonModel.For(false, activity, ready, true, false);
            Check(!unavailable.Visible && unavailable is { Status: null, Action: null },
                "the companion control is hidden when the stream renderer is unavailable");
        }

        Show(PhoneTextureButtonModel.For(true, null, null, false, false), null, "Prepare phone textures");
        Show(PhoneTextureButtonModel.For(true, new(false, null), null, false, false), "Preparing phone textures…", "Cancel");
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            Show(PhoneTextureButtonModel.For(true, active, ready, true, false), "Preparing 812 / 2,950", "Cancel");
            Show(PhoneTextureButtonModel.For(true, null, partial, true, false), null, "Textures left to prepare: 2,138");
        }
        finally { CultureInfo.CurrentCulture = culture; }
        Show(PhoneTextureButtonModel.For(true, active with { Cancelling = true }, null, false, false), "Cancelling…", null);
        Show(PhoneTextureButtonModel.For(true, null, ready, true, failed: true), null, "Retry texture preparation");
        Show(PhoneTextureButtonModel.For(true, null, ready, true, failed: false), null, "Phone textures ready");
        Show(PhoneTextureButtonModel.For(true, null, null, true, false), null, "New textures to prepare");
        Show(PhoneTextureButtonModel.For(true, null, failed, true, false), null, "Retry texture preparation");
        Show(PhoneTextureButtonModel.For(true, null, null, true, true), null, "Retry texture preparation");

        OlderPreparationExcludesCurrentAndIncomplete(ready, partial);
        Check(CouchCoopSeatModLayout.Top >= CouchCoopPhoneTextureButton.Height + CouchCoopPhoneTextureButton.Gap,
            "the control fits above the right-hand card in the QR dialog's design space");
        Console.WriteLine($"phone texture button: {_checks} checks passed");
    }

    private static void OlderPreparationExcludesCurrentAndIncomplete(
        CouchCoopPhoneTextureManifest ready, CouchCoopPhoneTextureManifest partial)
    {
        var root = Path.Combine(Path.GetTempPath(), "couch-texture-button-" + Guid.NewGuid().ToString("N"));
        var current = CouchCoopPhoneTextureManifest.PathFor(root, "version", "current");
        var older = CouchCoopPhoneTextureManifest.PathFor(root, "version", "older");
        try
        {
            Check(!CouchCoopPhoneTextureManifest.HasOtherFinished(current), "a missing cache has no prior preparation");
            Directory.CreateDirectory(Path.GetDirectoryName(older)!);
            const string legacy = """{"total":1,"counts":{"cache-hit":1},"finished":true,"timestamp":"2026-12-06T13:30:00Z"}""";
            File.WriteAllText(current, legacy);
            File.WriteAllText(older, legacy);
            Check(!CouchCoopPhoneTextureManifest.HasOtherFinished(current), "legacy preparation does not supply the new state");
            Show(PhoneTextureButtonModel.For(true, null, CouchCoopPhoneTextureManifest.Read(current), false, false),
                null, "Prepare phone textures");
            (ready with { Codec = "uastc" }).Write(older);
            Check(!CouchCoopPhoneTextureManifest.HasOtherFinished(current), "a finished different-codec manifest does not supply the new state");
            ready.Write(current);
            partial.Write(older);
            Check(!CouchCoopPhoneTextureManifest.HasOtherFinished(current), "current or incomplete manifests cannot supply the new state");
            ready.Write(older);
            Check(CouchCoopPhoneTextureManifest.HasOtherFinished(current), "preparation with a previous mod selection supplies the new state");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void Show(PhoneTextureButtonModel model, string? status, string? action)
    {
        Check(model.Visible, "stream availability makes the companion control visible in every state");
        Check(model.Status?.ResolveForLanguage("eng") == status, $"status reads {status}");
        Check(model.Action?.ResolveForLanguage("eng") == action, $"action reads {action}");
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException($"phone texture button: {description}");
        _checks++;
    }
}
