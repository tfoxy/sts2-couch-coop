using CouchCoop.Mod.Session;
using Godot;
using MegaCrit.Sts2.Core.Nodes.CommonUi;

namespace CouchCoop.Mod.HostUi.Shared;

/// <summary>Godot traverses the script's focus neighbours and the script watches viewport focus.
/// Use the game's modal bindings for actions the game consumes itself.</summary>
internal sealed class HostDialogInput : IDisposable
{
    private readonly Control _dialog;
    private readonly ModalHotkeys _hotkeys;
    private NControllerManager? _controller;
    private bool _disposed;

    internal HostDialogInput(Control dialog)
    {
        _dialog = dialog;
        _hotkeys = new(dialog, () => Invoke("cancel"), () => Invoke("accept"),
            () => Invoke(Input.IsKeyPressed(Key.Shift) ? "previous" : "next"),
            () => Invoke("scroll", -1), () => Invoke("scroll", 1), shoulders: true);
        SetPointer();
    }

    private void Invoke(string action, params Variant[] args)
    {
        if (!_disposed && GodotObject.IsInstanceValid(_dialog) && _dialog.IsVisibleInTree())
            _dialog.Call(action, args);
    }

    private void SetPointer()
    {
        if (_disposed) return;
        _dialog.Call("set_pointer", !CouchCoopHostInputMode.Read().WithoutMouse);
        Invoke("retake_focus");
    }

    internal void Bind()
    {
        CouchCoopHostPanelSetup.TryOptional("dialog-keys", _hotkeys.Bind);
        CouchCoopHostPanelSetup.TryOptional("dialog-input", () =>
        {
            _controller = NControllerManager.Instance;
            if (_controller is null) return;
            _controller.ControllerDetected += SetPointer;
            _controller.MouseDetected += SetPointer;
        });
    }

    internal void Reassert()
    {
        CouchCoopHostPanelSetup.TryOptional("dialog-keys", _hotkeys.Bind);
        CouchCoopHostPanelSetup.TryOptional("dialog-reassert", _hotkeys.Reassert);
        Invoke("retake_focus");
    }

    public void Dispose()
    {
        _disposed = true;
        CouchCoopHostPanelSetup.TryOptional("dialog-unbind", _hotkeys.Unbind);
        CouchCoopHostPanelSetup.TryOptional("dialog-input", () =>
        {
            if (_controller is null || !GodotObject.IsInstanceValid(_controller)) return;
            _controller.ControllerDetected -= SetPointer;
            _controller.MouseDetected -= SetPointer;
        });
    }
}
