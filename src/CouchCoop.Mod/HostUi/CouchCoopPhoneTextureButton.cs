using CouchCoop.Mod.Session;
using Godot;

namespace CouchCoop.Mod.HostUi;

/// <summary>Phone texture preparation above the QR dialog's right-hand companion card.</summary>
internal sealed partial class CouchCoopPhoneTextureButton : Panel
{
    internal const float Height = 52f;
    internal const float Gap = 8f;
    private const float CancelWidth = 132f;
    private const int FontSize = 21;

    private readonly Button _action = new() { Name = "Action", TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
    private readonly Label _status = new()
    {
        Name = "Status",
        MouseFilter = MouseFilterEnum.Ignore,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        AutowrapMode = TextServer.AutowrapMode.WordSmart,
        ClipText = true,
    };
    private HeadlessClientManager? _manager;
    private CouchCoopPhoneTexturePrepareRequest? _request;
    private CouchCoopPhoneTextureManifest? _manifest;
    private bool _hasOlder;
    private bool _canFocus = true;
    private ulong? _lastPressFrame;

    internal Action? FocusChainChanged { get; set; }

    internal CouchCoopPhoneTextureButton()
    {
        Name = "CouchCoopPhoneTextures";
        Visible = false;
        MouseFilter = MouseFilterEnum.Stop;
        AnchorLeft = AnchorRight = AnchorTop = AnchorBottom = .5f;
        OffsetLeft = CouchCoopSeatModLayout.Left - 960f;
        OffsetRight = OffsetLeft + CouchCoopSeatModLayout.Width;
        OffsetBottom = -CouchCoopSeatModLayout.Height / 2f - Gap;
        OffsetTop = OffsetBottom - Height;
        var background = Color.FromHtml(HostLobbyQrOverlayLayout.DefaultPanelColorHtml) with { A = 1f };
        var border = background.Blend(Color.FromHtml(HostLobbyQrOverlayLayout.DefaultPanelBorderColorHtml));
        AddThemeStyleboxOverride("panel", CouchCoopGameUiTheme.CreateFallbackStyle(
            background, border, cornerRadius: 8, borderWidth: 2));
        _status.AddThemeColorOverride("font_color", CouchCoopGameUiTheme.ConnectionExplanationCream);
        AddChild(_status);
        AddChild(_action);
    }

    internal void Install()
    {
        _action.Pressed += Activate;
        Connect(Node.SignalName.TreeExiting, Callable.From(Unbind));
        RefreshLocalization();
    }

    internal void Bind(HeadlessClientManager? manager)
    {
        if (!ReferenceEquals(_manager, manager))
        {
            Unbind();
            _manager = manager;
            if (_manager is not null) _manager.PhoneTexturePrepareChanged += OnPreparationChanged;
        }
        RefreshSelection();
    }

    internal void Unbind()
    {
        if (_manager is not null) _manager.PhoneTexturePrepareChanged -= OnPreparationChanged;
        _manager = null;
    }

    internal void RefreshSelection()
    {
        _request = _manager?.PhoneTexturePrepareRequest();
        ReadManifests();
        Render();
    }

    internal void RefreshLocalization()
    {
        CouchCoopGameUiTheme.ApplyFont(_status, CouchCoopGameUiTheme.KreonBoldGlyphSpaceOne, FontSize);
        CouchCoopGameUiTheme.ApplyFont(_action, CouchCoopGameUiTheme.KreonBoldGlyphSpaceOne, FontSize);
        Render();
    }

    internal void SetFocusEnabled(bool enabled)
    {
        _canFocus = enabled;
        UpdateFocus();
    }

    internal void AppendFocusChain(List<Control> chain)
    {
        if (_action.FocusMode == FocusModeEnum.All) chain.Add(_action);
    }

    private void Activate()
    {
        if (_manager is null || _request is null || !IsVisibleInTree()) return;
        // The same control changes from Prepare to Cancel. Ignore a second activation in one frame.
        var frame = Engine.GetProcessFrames();
        if (_lastPressFrame == frame) return;
        _lastPressFrame = frame;
        if (_manager.PhoneTexturePrepareActivity is not null) _manager.CancelPhoneTexturePreparation();
        else _manager.StartPhoneTexturePreparation(_request);
    }

    private void OnPreparationChanged()
    {
        if (_manager?.PhoneTexturePrepareActivity is null) ReadManifests();
        Render();
    }

    private void ReadManifests()
    {
        _manifest = _request is null ? null : CouchCoopPhoneTextureManifest.Read(_request.ManifestPath);
        _hasOlder = _request is not null && _manifest is not { Finished: true }
            && CouchCoopPhoneTextureManifest.HasOtherFinished(_request.ManifestPath);
    }

    private void Render()
    {
        var width = CouchCoopSeatModLayout.Width;
        var failed = _request is not null && _manager?.PhoneTexturePrepareFailedPath == _request.ManifestPath;
        var model = PhoneTextureButtonModel.For(_manager is not null && _request is not null,
            _manager?.PhoneTexturePrepareActivity, _manifest, _hasOlder, failed);
        var hadAction = _action.FocusMode == FocusModeEnum.All;
        Visible = model.Visible;
        _status.Visible = model.Status.HasValue;
        _action.Visible = model.Action.HasValue;
        _status.Text = model.Status?.Resolve() ?? string.Empty;
        _status.AccessibilityName = _status.Text;
        _action.Text = model.Action?.Resolve() ?? string.Empty;
        _action.AccessibilityName = _action.Text;

        var actionLeft = _status.Visible ? width - CancelWidth : 0;
        _action.Position = new Vector2(actionLeft, 0);
        _action.Size = new Vector2(width - actionLeft, Height);
        _status.Position = new Vector2(8, 0);
        _status.Size = new Vector2((_action.Visible ? actionLeft : width) - 16, Height);
        UpdateFocus();
        if (hadAction != (_action.FocusMode == FocusModeEnum.All)) FocusChainChanged?.Invoke();
    }

    private void UpdateFocus()
    {
        var reachable = _canFocus && Visible && _action.Visible;
        if (!reachable && _action.HasFocus()) _action.ReleaseFocus();
        _action.FocusMode = reachable ? FocusModeEnum.All : FocusModeEnum.None;
    }
}
