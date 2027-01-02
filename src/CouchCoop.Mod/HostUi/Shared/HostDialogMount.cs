using CouchCoop.Mod.Session;
using CouchCoop.Mod.Runtime;
using Godot;

namespace CouchCoop.Mod.HostUi.Shared;

/// <summary>Retained by a lobby panel or pause row. The original dialog is retained, the shared one
/// is instantiated for each opening. Both stay under their input-owning screen.</summary>
internal sealed class HostDialogMount
{
    private static readonly HostDialogPack Pack = new(CouchCoopLog.Stderr);
    private readonly Control _parent;
    private readonly bool _lobby;
    private readonly QrSelectionModel _selection = new();
    private CouchCoopQrDialog? _old;
    private SharedHostDialog? _shared;
    private CouchCoopDirectIpSetupDialog? _guide;
    private bool _openingGuide;
    private bool _closing;
    private bool _solo;
    private bool _refreshing;

    internal static bool SharedEnabled => Pack.Enabled;
    internal static void Initialize() => Pack.Initialize(HostLibrary.DialogPath(HostLibrary.DefaultAssemblyDirectory()));

    internal HostDialogMount(Control parent, bool lobby)
    {
        _parent = parent;
        _lobby = lobby;
        if (!Pack.Enabled) AttachOriginal();
    }

    private void AttachOriginal()
    {
        _old = new CouchCoopQrDialog { Solo = _solo, Closed = () => Closed?.Invoke() };
        _parent.AddChild(_old);
    }

    internal Action? Closed { get; set; }
    internal bool SharedOpen => _shared is not null || _guide?.IsOpen == true;
    internal bool IsOpen => SharedOpen || _old?.IsOpen == true;
    internal bool Solo
    {
        get => _solo;
        set
        {
            if (_solo == value) return;
            _solo = value;
            _shared?.SetSolo(value);
            if (_old is not null) _old.Solo = value;
        }
    }

    internal void Install() => _old?.Install();
    internal void ApplyLayout() => _old?.ApplyLayout();
    internal void RefreshLocalization(CouchCoopHostUiSnapshot snapshot)
    {
        _old?.RefreshLocalization(snapshot);
        _guide?.RefreshText();
    }

    internal void LobbyTick(CouchCoopHostUiSnapshot snapshot)
    {
        _old?.RefreshSecureAvailability(snapshot);
        _old?.RefreshConnections();
        _old?.ReassertWhileOpen();
        _shared?.Reassert();
        if (_guide?.IsOpen == true)
        {
            _guide.Refresh(snapshot.DirectIpHttps);
            _guide.ReassertWhileOpen();
        }
    }

    internal void Open(CouchCoopHostUiSnapshot snapshot, bool focusWay = false)
    {
        if (SharedOpen) return;
        if (Pack.Enabled)
        {
            var session = new HostDialogSession(Solo, _selection, OpenGuide,
                _lobby ? CouchCoopQrHostPanelController.AlertPending : null,
                CouchCoopQrHostPanelController.ContinueAlert);
            _shared = new(Pack, session, GameNextFrame.Schedule, OnClosed);
            if (_shared.TryOpen(_parent, focusWay)) return;
            _shared = null;
        }

        if (_old is null)
        {
            AttachOriginal();
            Install();
            RefreshLocalization(snapshot);
        }
        _old!.Open(snapshot);
        KeepRefreshed();
    }

    // The lobby's panel refreshes an open dialog four times a second. A pause menu has no such tick, so without
    // this one the original dialog goes on saying that it prepares HTTPS after HTTPS is ready. It runs only while
    // the original dialog or the setup guide is open: the shared dialog listens for changes itself.
    private void KeepRefreshed()
    {
        if (_lobby || _refreshing || _parent.GetTree() is not { } tree) return;
        _refreshing = true;
        GameDeferred.Delay(tree, 0.25, () =>
        {
            _refreshing = false;
            if (!GodotObject.IsInstanceValid(_parent) || _old?.IsOpen != true && _guide?.IsOpen != true) return;
            var snapshot = CouchCoopMod.HostUiSnapshot;
            _old?.RefreshSecureAvailability(snapshot);
            _old?.RefreshConnections();
            _guide?.Refresh(snapshot.DirectIpHttps);
            KeepRefreshed();
        });
    }

    internal void Close()
    {
        _closing = true;
        try
        {
            _shared?.Close();
            _guide?.Close();
            _old?.Close();
        }
        finally { _closing = false; }
    }

    private void OnClosed()
    {
        _shared = null;
        // Also under a hidden screen: the lobby's button must be there when the screen returns.
        if (!_openingGuide && GodotObject.IsInstanceValid(_parent))
            Closed?.Invoke();
    }

    private void OpenGuide()
    {
        if (_guide is null)
        {
            _guide = new CouchCoopDirectIpSetupDialog();
            CouchCoopStreamSkip.Stamp(_guide);
            _parent.AddChild(_guide);
            _guide.Install();
            _guide.Closed = () =>
            {
                if (!_closing && GodotObject.IsInstanceValid(_parent) && _parent.IsVisibleInTree())
                    Open(CouchCoopMod.HostUiSnapshot, focusWay: true);
            };
        }
        _openingGuide = true;
        try
        {
            _shared?.Close();
            _guide.Open(CouchCoopMod.HostUiSnapshot.DirectIpHttps);
            KeepRefreshed();
        }
        finally
        {
            _openingGuide = false;
            if (!IsOpen) Closed?.Invoke();
        }
    }
}
