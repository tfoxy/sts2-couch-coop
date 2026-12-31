using System.Net.NetworkInformation;
using System.Text.Json.Nodes;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Localization;
using CouchCoop.Mod.Session;
using Godot;
using Dictionary = Godot.Collections.Dictionary;

namespace CouchCoop.Mod.HostUi.Shared;

/// <summary>Live data and commands for a single opening, under either the lobby or the pause menu.</summary>
internal sealed class HostDialogSession(bool solo, QrSelectionModel selection, Action setup,
    Func<bool>? alertPending, Action<CouchCoopText> continueNotice) : IHostDialogSession
{
    private readonly HeadlessClientManager? _seats = CouchCoopMod.HotServerHost?.HeadlessManager as HeadlessClientManager;
    private readonly object _networkGate = new();
    private bool _reading;
    private bool _readAgain;
    private volatile bool _networksRead;
    private IReadOnlyList<QrHostOption>? _options;
    private Action _changed = null!;
    private HostDialogState? _state;
    private HostDialogCommands _commands = null!;
    private HostDialogInput? _input;
    private HostDialogModSnapshot? _mods;
    private HostDialogTextureSnapshot? _textures;
    private (int First, int Last)? _ports;
    private volatile bool _portsDirty = true;
    private bool _texturesDirty = true;
    private volatile bool _disposed;
    private readonly HostDialogTips _tips = new();
    private Callable _report;
    private readonly Callable _playSound = Callable.From<string>(HostDialogButton.PlaySound);
    private readonly Callable _makeButton = Callable.From<string, string, Dictionary>(HostDialogButton.Make);

    public bool Solo { get; set; } = solo;
    public string Language => HostDialogState.LanguageTag(CouchCoopLocalization.Language);

    public void Start(Control dialog, Action changed, Action<bool> copied, Action<IReadOnlyList<string>> acknowledge)
    {
        _changed = changed;
        _commands = new(HostDialogCommands.ForHost(_seats, setup, Continue), copied, sections =>
        {
            if (sections.Contains("mods")) _mods = null;
            if (sections.Contains("textures")) _texturesDirty = true;
            acknowledge(sections);
        });
        CouchCoopStreamSkip.Stamp(dialog);
        _commands.Open();
        _input = new HostDialogInput(dialog);
        _report = Callable.From<string, string>(id => _state is null ? "" : _commands.Report(id, _state));
        ConnectionRegistry.Shared.SnapshotChanged += changed;
        CouchCoopHostUiNotices.TransportChanged += changed;
        CouchCoopHostUiNotices.MdnsChanged += ReadNetworks;
        CouchCoopHostUiServices.AvailabilityChanged += ReadNetworks;
        DirectIpHttpsHostService.StateChanged += ReadNetworks;
        CouchCoopLocalization.LanguageChanged += changed;
        CouchPlayModeStore.Changed += OnPlay;
        SessionWebTransportStore.Changed += OnTransport;
        if (_seats is not null) _seats.PhoneTexturePrepareChanged += OnTextures;
        NetworkChange.NetworkAddressChanged += OnNetwork;
        ReadNetworks();
        // The seat cap can consult the current lobby. Never ask for it in the opening callback.
        if (!Solo && SessionWebTransportStore.Current == SessionWebTransportMode.Seat) changed();
    }

    private void Continue()
    {
        if (_state?.Snapshot.TransportNote is { } drawn) continueNotice(drawn);
    }

    public Dictionary Options() => new()
    {
        ["game"] = "Slay the Spire 2", ["report"] = _report, ["show_tip"] = _tips.ShowTip,
        ["make_button"] = _makeButton, ["play_sound"] = _playSound, ["help"] = Help(),
        ["look"] = HostDialogLook.Create(CouchCoopGameUiTheme.ResolveBodyFont(),
            CouchCoopGameUiTheme.ResolveBoldFont(CouchCoopGameUiTheme.KreonBoldGlyphSpaceOne)),
    };

    // One more step of "Phone can't connect?": where each system keeps its permission.
    private static Godot.Collections.Array Help() => [new Dictionary
    {
        ["title"] = CouchCoopLocalization.Resolve("couchcoop_connection_error_reachability_summary"),
        ["text"] = CouchCoopLocalization.Resolve("couchcoop_connection_error_reachability_action"),
    }];

    public void Command(string name, IReadOnlyDictionary<string, string> args)
    {
        if (name == "opened") _input!.Bind();
        if (_state is not null) _commands.Handle(name, args, _state, stale: _state.Snapshot.Solo != Solo);
    }

    public void Reassert() => _input?.Reassert();

    public IReadOnlyDictionary<string, JsonNode> Read()
    {
        if (_state is not null && _state.Snapshot.Solo != Solo)
        {
            _mods = null;
            _portsDirty = true;
            _commands.ClearModSelection();
        }
        // Read the flag before taking the list: a list published in between is taken with the next refresh.
        var readingNetworks = !_networksRead;
        var options = Interlocked.Exchange(ref _options, null);
        if (options is not null)
            selection.Refresh(options, selection.Network is null ? CouchCoopQrSelectionPreference.Read() : selection.Memory);
        if (_portsDirty && !Solo && _state is not null)
        {
            _portsDirty = false;
            _ports = _seats?.SeatUdpPorts();
        }
        if (_texturesDirty)
        {
            _texturesDirty = false;
            _textures = Textures();
        }
        _mods ??= Solo ? new([], []) : new(SeatModSelectionService.Shared.ReadInventory(),
            SeatModSelectionService.Shared.ReadExplicitlyDisabled());
        _state = new HostDialogState(new(selection, Solo, CouchCoopMod.HostUiSnapshot.DirectIpHttps,
            ConnectionRegistry.Shared.Snapshot(), _textures!, _mods with { Pending = _commands.PendingMods, Note = _commands.ModNote },
            CouchPlayModeStore.Current, CouchCoopHostUiNotices.HostTransportNote, _ports, alertPending?.Invoke() == true, readingNetworks));
        return _state.Sections;
    }

    private HostDialogTextureSnapshot Textures()
    {
        if (_seats?.PhoneTexturePrepareActivity is { } active) return new(true, active);
        if (_seats?.PhoneTexturePrepareRequest() is not { } request) return new(false);
        var manifest = CouchCoopPhoneTextureManifest.Read(request.ManifestPath);
        return new(true, Manifest: manifest,
            HasOlder: manifest is not { Finished: true } && CouchCoopPhoneTextureManifest.HasOtherFinished(request.ManifestPath),
            Failed: _seats.PhoneTexturePrepareFailedPath == request.ManifestPath);
    }

    private void OnPlay(CouchPlayMode _) => _changed();
    private void OnTextures()
    {
        _texturesDirty = true;
        _changed();
    }

    private void OnTransport(SessionWebTransportMode _)
    {
        _portsDirty = true;
        _changed();
    }

    private void OnNetwork(object? sender, EventArgs args) => ReadNetworks();

    // Join links enumerate adapters too. Keep the whole read off the game thread, and serialize
    // overlapping notifications so a slow read cannot replace a newer address list.
    private void ReadNetworks()
    {
        lock (_networkGate)
        {
            if (_disposed) return;
            if (_reading) { _readAgain = true; return; }
            _reading = true;
        }
        _ = Task.Run(() =>
        {
            IReadOnlyList<QrHostOption>? result = null;
            try { result = QrHostOptions.ForHost(CouchCoopMod.HostUiSnapshot); }
            catch (Exception error) { CouchCoopLog.Stderr($"host dialog networks: {error.Message}"); }
            lock (_networkGate)
            {
                _reading = false;
                if (_disposed) return;
                if (_readAgain)
                {
                    _readAgain = false;
                    ReadNetworks();
                    return;
                }
                Interlocked.Exchange(ref _options, result);
                _networksRead = true;
            }
            _changed();
        });
    }

    public void Dispose()
    {
        _disposed = true;
        ConnectionRegistry.Shared.SnapshotChanged -= _changed;
        CouchCoopHostUiNotices.TransportChanged -= _changed;
        CouchCoopHostUiNotices.MdnsChanged -= ReadNetworks;
        CouchCoopHostUiServices.AvailabilityChanged -= ReadNetworks;
        DirectIpHttpsHostService.StateChanged -= ReadNetworks;
        CouchCoopLocalization.LanguageChanged -= _changed;
        CouchPlayModeStore.Changed -= OnPlay;
        SessionWebTransportStore.Changed -= OnTransport;
        if (_seats is not null) _seats.PhoneTexturePrepareChanged -= OnTextures;
        NetworkChange.NetworkAddressChanged -= OnNetwork;
        _commands?.Dispose();
        _input?.Dispose();
        _tips.Hide();
    }
}
