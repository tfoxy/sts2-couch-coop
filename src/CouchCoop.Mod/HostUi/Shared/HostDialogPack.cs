using System.IO;
using CouchCoop.Mod.Session;
using Godot;

namespace CouchCoop.Mod.HostUi.Shared;

/// <summary>One startup decision for the host process. A broken pack stays disabled.</summary>
internal sealed class HostDialogPack(Action<string> log)
{
    private PackedScene? _scene;
    private bool _initialized;
    private bool _failed;
    internal bool Enabled => _scene is not null;

    internal void Initialize(string path)
    {
        if (_initialized) return;
        _initialized = true;
        if (System.Environment.GetEnvironmentVariable("COUCHCOOP_HOST_DIALOG") != "new") return;
        try
        {
            if (!File.Exists(path) || !ProjectSettings.LoadResourcePack(path))
                throw new InvalidDataException("Cannot mount couch_host_ui.pck");
            _scene = ResourceLoader.Load<PackedScene>("res://couch_host_ui/dialog.tscn")
                ?? throw new InvalidDataException("Cannot load dialog scene");
            Create().Free();
            SessionWebTransportStore.UseSharedDialog(true);
        }
        catch (Exception error) { Disable(error); }
    }

    internal Control Create()
    {
        var node = _scene!.Instantiate();
        if (node is Control dialog && dialog.HasSignal("command") && dialog.HasSignal("closed")
            && new[] { "setup", "open", "close", "update", "copied", "cancel", "accept", "move",
                "previous", "next", "scroll", "set_pointer", "retake_focus" }.All(method => dialog.HasMethod(method)))
            return dialog;
        node?.Free();
        throw new InvalidDataException("Cannot instantiate host dialog script");
    }

    internal void Disable(Exception error)
    {
        if (_failed) return;
        _failed = true;
        _scene = null;
        log($"Shared host dialog unavailable, using original dialog: {error.Message}");
        SessionWebTransportStore.UseSharedDialog(false);
    }
}
