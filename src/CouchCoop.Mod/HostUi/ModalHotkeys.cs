using System.Runtime.CompilerServices;
using CouchCoop.Mod.Session;
using Godot;
using MegaCrit.Sts2.Core.ControllerInput;

namespace CouchCoop.Mod.HostUi;

/// <summary>One modal's game bindings, including the keyboard actions it creates and owns.</summary>
internal sealed class ModalHotkeys
{
    private readonly Control _owner;
    private readonly bool _shoulders;
    private readonly Action _closeAction;
    private readonly Action _selectAction;
    private readonly Action _tabAction;
    private readonly Action _pageUpAction;
    private readonly Action _pageDownAction;
    private readonly StringName _tabKey;
    private readonly StringName _pageUpKey;
    private readonly StringName _pageDownKey;
    // The InputMap actions THIS dialog created, so unbinding erases only those. The three names are
    // instance-id scoped, so nothing collides today -- but "erase whatever is registered under this name"
    // is the shape of a bug that deletes a game action permanently and leaves the engine logging a missing
    // action for every input event afterwards, which is not a failure a player could ever attribute to us.
    private readonly HashSet<StringName> _ownedInputActions = [];

    private bool _cancelBound;

    internal ModalHotkeys(Control owner, Action close, Action select, Action tab, Action pageUp, Action pageDown,
        bool shoulders = false)
    {
        _owner = owner;
        _shoulders = shoulders;
        _closeAction = close;
        _selectAction = select;
        _tabAction = tab;
        _pageUpAction = pageUp;
        _pageDownAction = pageDown;
        var inputPrefix = $"couchcoop_modal_{owner.GetInstanceId()}";
        _tabKey = new StringName($"{inputPrefix}_tab");
        _pageUpKey = new StringName($"{inputPrefix}_page_up");
        _pageDownKey = new StringName($"{inputPrefix}_page_down");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void Bind()
    {
        if (_cancelBound)
        {
            return;
        }

        try
        {
            _cancelBound = true;
            var hotkeys = CouchCoopGameHotkeys.Shared;
            if (!hotkeys.TryPush(MegaInput.cancel, _owner, _closeAction)
                || !hotkeys.TryPush(MegaInput.pauseAndBack, _owner, _closeAction)
                || !hotkeys.TryPush(MegaInput.select, _owner, _selectAction)
                || !BindKeyboardAction(_tabKey, Key.Tab, _tabAction)
                || !BindKeyboardAction(_pageUpKey, Key.Pageup, _pageUpAction)
                || !BindKeyboardAction(_pageDownKey, Key.Pagedown, _pageDownAction))
            {
                Unbind();
            }
        }
        catch (Exception exception)
        {
            // Roll back partial registration so the next heartbeat can retry cleanly.
            _cancelBound = true;
            Unbind();
            CouchCoopLog.Stderr($"modal cancel bind failed name={_owner.Name} detail={exception.GetType().Name}: {exception.Message}");
        }
    }

    internal void Reassert()
    {
        if (!_cancelBound || !_owner.Visible)
        {
            return;
        }

        try
        {
            var hotkeys = CouchCoopGameHotkeys.Shared;
            hotkeys.TryRemove(MegaInput.cancel, _owner, _closeAction);
            hotkeys.TryPush(MegaInput.cancel, _owner, _closeAction);
            hotkeys.TryRemove(MegaInput.pauseAndBack, _owner, _closeAction);
            hotkeys.TryPush(MegaInput.pauseAndBack, _owner, _closeAction);
            hotkeys.TryRemove(MegaInput.select, _owner, _selectAction);
            hotkeys.TryPush(MegaInput.select, _owner, _selectAction);
            ReassertKeyboardAction(_tabKey, _tabAction);
            ReassertKeyboardAction(_pageUpKey, _pageUpAction);
            ReassertKeyboardAction(_pageDownKey, _pageDownAction);
        }
        catch (Exception exception)
        {
            CouchCoopLog.Stderr($"modal cancel reassert failed name={_owner.Name} detail={exception.GetType().Name}: {exception.Message}");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void Unbind()
    {
        if (!_cancelBound)
        {
            return;
        }

        _cancelBound = false;
        try
        {
            var hotkeys = CouchCoopGameHotkeys.Shared;
            hotkeys.TryRemove(MegaInput.cancel, _owner, _closeAction);
            hotkeys.TryRemove(MegaInput.pauseAndBack, _owner, _closeAction);
            hotkeys.TryRemove(MegaInput.select, _owner, _selectAction);
            UnbindKeyboardAction(_tabKey, _tabAction);
            UnbindKeyboardAction(_pageUpKey, _pageUpAction);
            UnbindKeyboardAction(_pageDownKey, _pageDownAction);
        }
        catch (Exception exception)
        {
            CouchCoopLog.Stderr($"modal cancel unbind failed name={_owner.Name} detail={exception.GetType().Name}: {exception.Message}");
        }
    }

    private bool BindKeyboardAction(StringName action, Key key, Action callback)
    {
        if (!InputMap.HasAction(action))
        {
            InputMap.AddAction(action);
            InputMap.ActionAddEvent(action, new InputEventKey { Keycode = key });
            if (_shoulders && key is Key.Pageup or Key.Pagedown)
                InputMap.ActionAddEvent(action, new InputEventJoypadButton
                {
                    ButtonIndex = key == Key.Pageup ? JoyButton.LeftShoulder : JoyButton.RightShoulder,
                });
            _ownedInputActions.Add(action);
        }
        return CouchCoopGameHotkeys.Shared.TryPush(action, _owner, callback);
    }

    private void ReassertKeyboardAction(StringName action, Action callback)
    {
        CouchCoopGameHotkeys.Shared.TryRemove(action, _owner, callback);
        CouchCoopGameHotkeys.Shared.TryPush(action, _owner, callback);
    }

    private void UnbindKeyboardAction(StringName action, Action callback)
    {
        CouchCoopGameHotkeys.Shared.TryRemove(action, _owner, callback);
        // Only what this dialog created. An action registered by the game (or another mod) under the same
        // name is theirs to erase, not ours.
        if (_ownedInputActions.Remove(action) && InputMap.HasAction(action)) InputMap.EraseAction(action);
    }
}
