using Godot;

namespace CouchCoop.Mod.HostUi.Shared;

internal sealed class HostDialogTips
{
    private Control? _owner;
    internal Callable ShowTip { get; }

    internal HostDialogTips() => ShowTip = Callable.From<Control, string, string>(Show);

    private void Show(Control owner, string title, string text)
    {
        Hide();
        if (!CouchCoopQrHoverTips.ShowShared(owner, title, text)) return;
        _owner = owner;
        owner.MouseExited += Hide;
        owner.FocusExited += Hide;
        owner.TreeExiting += Hide;
        owner.VisibilityChanged += Hide;
    }

    internal void Hide()
    {
        var owner = _owner;
        _owner = null;
        if (owner is null || !GodotObject.IsInstanceValid(owner)) return;
        owner.MouseExited -= Hide;
        owner.FocusExited -= Hide;
        owner.TreeExiting -= Hide;
        owner.VisibilityChanged -= Hide;
        CouchCoopQrHoverTips.Remove(owner);
    }
}
