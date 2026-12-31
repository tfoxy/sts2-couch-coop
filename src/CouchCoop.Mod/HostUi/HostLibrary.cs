using System.Text.Json;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Session;
using CouchHost;

namespace CouchCoop.Mod.HostUi;

/// <summary>
/// The shared host library (godot-couch-client, <c>docs/host-library.md</c>), and the ONE place that decides
/// whether it is available for this process.
/// </summary>
/// <remarks>
/// <para>
/// The decision is made at the first use and holds for the life of the process. The reason for an unavailable
/// library is logged once, when the file is missing, does not load or has another ABI version.
/// </para>
/// <para>
/// The holder takes one handle and gives it back at <see cref="Release"/> (mod shutdown). A later use takes a new
/// one. This class never starts the host, so it has no thread, socket or timer: <see cref="HostAnnouncer"/> does,
/// with a handle of its own.
/// </para>
/// </remarks>
internal sealed class HostLibrary
{
    public const string UnavailableCode = "host-library-unavailable";

    // Below the payload root, which release lanes share; `lanes/<version>/` may hold no other files.
    public const string PayloadDirectoryName = "couch-host";

    private static readonly HostLibrary ProcessHolder = new(
        DefaultAssemblyDirectory(),
        // Both sinks: only the game's logger reaches godot.log, and a seat's launcher reads stderr.
        message =>
        {
            CouchCoopLog.Stderr(message);
            CouchCoopLog.Info(message);
        });

    private static HostLibrary? _testHolder;

    private readonly object _gate = new();
    private readonly string _assemblyDirectory;
    private readonly Action<string> _log;
    private readonly uint _abiVersion;
    private bool _decided;
    private string? _unavailableDetail;
    private bool _reportedUnavailable;
    private CouchHostNative? _native;
    private CouchHostSession? _session;
    private readonly object _configureGate = new();
    // What the library was last told about the game, and by which handle: a new one has a host that knows nothing.
    private (CouchHostSession Session, string Request)? _told;
    private string? _configuredHost;
    private long _hostRevision;

    // Only enqueue work in a subscriber: this notification runs under the configure gate, including on UDP.
    internal event Action? HostChanged;

    internal HostLibrary(
        string assemblyDirectory,
        Action<string> log,
        uint abiVersion = CouchHostNative.AbiVersion)
    {
        _assemblyDirectory = assemblyDirectory;
        _log = log;
        _abiVersion = abiVersion;
    }

    /// <summary>The process's holder.</summary>
    public static HostLibrary Current => _testHolder ?? ProcessHolder;

    internal static string DialogPath(string assemblyDirectory) => Path.GetFullPath(Path.Combine(
        CouchCoopHostUiServices.ResolvePayloadRoot(assemblyDirectory), PayloadDirectoryName, "couch_host_ui.pck"));

    /// <summary>Test seam: makes <paramref name="holder"/> the <see cref="Current"/> one until disposed.</summary>
    internal static IDisposable UseForTest(HostLibrary holder) => new TestScope(holder);

    /// <summary>The library's file for this system, below the payload root of an assembly directory.</summary>
    internal static string LibraryPath(string assemblyDirectory)
    {
        var (system, file) = OperatingSystem.IsWindows() ? ("windows", "couch_host.dll")
            : OperatingSystem.IsMacOS() ? ("macos", "libcouch_host.dylib")
            : ("linux", "libcouch_host.so");
        return Path.GetFullPath(Path.Combine(
            CouchCoopHostUiServices.ResolvePayloadRoot(assemblyDirectory), PayloadDirectoryName, system, file));
    }

    /// <summary>Whether this process uses the library. Decides it on the first call.</summary>
    public bool Available => Session() is not null;

    /// <summary>Once per process, at discovery startup, explain the unavailable automatic discovery.</summary>
    internal void ReportUnavailable(ConnectionRegistry registry)
    {
        string detail;
        lock (_gate)
        {
            if (Session() is not null || _reportedUnavailable || _unavailableDetail is not { } reason) return;
            _reportedUnavailable = true;
            detail = reason;
        }

        registry.ReportHostIssue(UnavailableCode, "Players can't find this game automatically.",
            "They can still join with the QR code. To fix this, install the mod again and restart the game.",
            detail, isWarning: true);
    }

    /// <summary>
    /// One request to the library. <see langword="false"/> means the library is unavailable. A request the
    /// library was asked and could not answer is <see langword="true"/> with an empty response, and is logged.
    /// </summary>
    public bool TryCall(string request, out string response)
    {
        response = "";
        if (Session() is not { } session)
        {
            return false;
        }

        response = Call(session, request);
        return true;
    }

    /// <summary>
    /// <paramref name="request"/> after <paramref name="configure"/>, which is sent only when it is not what the
    /// library was last told. Both under one lock, so that no other caller's facts come in between. Otherwise as
    /// <see cref="TryCall"/>.
    /// </summary>
    public bool TryCallConfigured(string configure, string request, out string response)
    {
        response = "";
        if (Session() is not { } session)
        {
            return false;
        }

        lock (_configureGate)
        {
            if (_told is not { } told || told.Session != session || told.Request != configure)
            {
                // Remembered even when refused: the same facts would be refused again at every probe.
                var status = session.Call(configure, out _);
                if (status == Status.Ok) RecordConfiguredHost(configure);
                else _log($"host-library call failed status={(int)status}");
                _told = (session, configure);
            }

            response = Call(session, request);
        }

        return true;
    }

    // The announcer also configures the same native host, through its own handle. Order that call with probes
    // and forget any different facts we had cached, so a delayed announcer cannot leave subsequent replies stale.
    internal Status ConfigureAnnouncer(CouchHostSession session, string request, out string response)
    {
        lock (_configureGate)
        {
            if (_told is { } told && told.Request != request) _told = null;
            var status = session.Call(request, out response);
            if (status == Status.Ok) RecordConfiguredHost(request);
            return status;
        }
    }

    private void RecordConfiguredHost(string request)
    {
        using var document = JsonDocument.Parse(request);
        var host = document.RootElement.GetProperty("configure").GetProperty("host").GetString();
        if (host == _configuredHost) return;
        _configuredHost = host;
        Interlocked.Increment(ref _hostRevision);
        HostChanged?.Invoke();
    }

    // Associate the read with the exact configuration the library receives it under. These calls return
    // immediately, even when Windows is working; the configure gate never waits for a reading to finish.
    internal long? ReadFirewall(IAnnouncerHandle handle, long? previous, Action<string> log)
    {
        if (previous == Interlocked.Read(ref _hostRevision)) return previous;
        lock (_configureGate)
            return HostAnnouncer.ReadFirewall(handle, previous, _hostRevision, log);
    }

    private string Call(CouchHostSession session, string request)
    {
        var status = session.Call(request, out var response);
        if (status == Status.Ok)
        {
            return response;
        }

        _log($"host-library call failed status={(int)status}");
        return "";
    }

    /// <summary>
    /// A further handle, which the caller disposes, for a holder that waits on it. Null when the library is unavailable.
    /// </summary>
    public CouchHostSession? AcquireOwn()
    {
        if (Session() is null)
        {
            return null;
        }

        lock (_gate)
        {
            CouchHostSession? own = null;
            _native?.TryAcquire(out own, _abiVersion);
            return own;
        }
    }

    /// <summary>Gives the handle back. The decision stands.</summary>
    public void Release()
    {
        lock (_gate)
        {
            _session?.Dispose();
            _session = null;
        }
    }

    /// <summary>Whether a handle is held now.</summary>
    internal bool Holding
    {
        get { lock (_gate) return _session is not null; }
    }

    private CouchHostSession? Session()
    {
        lock (_gate)
        {
            if (!_decided)
            {
                _decided = true;
                Decide();
            }
            else if (_session is null && _native is { } native)
            {
                // Released and used again. The ABI was accepted once, so this retains the same library.
                native.TryAcquire(out _session, _abiVersion);
            }

            return _session;
        }
    }

    private void Decide()
    {
        try
        {
            var path = LibraryPath(_assemblyDirectory);
            if (!File.Exists(path))
            {
                Unavailable($"host-library off reason=missing path={path}");
                return;
            }

            var native = CouchHostNative.Load(path);
            var found = native.LibraryAbiVersion;
            var status = found == _abiVersion ? native.TryAcquire(out _session, _abiVersion) : Status.Abi;
            if (status != Status.Ok)
            {
                Unavailable($"host-library off reason={(status == Status.Abi
                    ? $"abi-version library={found} mod={_abiVersion}"
                    : $"acquire status={(int)status}")} path={path}");
                return;
            }

            _native = native;
            _log($"host-library loaded abi={found} path={path}");
        }
        catch (Exception exception)
        {
            // A failed load leaves manual joins available.
            Unavailable($"host-library off reason=load-failed detail={exception.GetType().Name}: {exception.Message}");
        }
    }

    private void Unavailable(string detail)
    {
        _unavailableDetail = detail.ReplaceLineEndings(" ").Trim();
        _log(_unavailableDetail);
    }

    internal static string DefaultAssemblyDirectory()
    {
        var directory = Path.GetDirectoryName(typeof(HostLibrary).Assembly.Location);
        return string.IsNullOrWhiteSpace(directory) ? AppContext.BaseDirectory : directory;
    }

    private sealed class TestScope : IDisposable
    {
        private readonly HostLibrary? _previous;

        public TestScope(HostLibrary holder)
        {
            _previous = _testHolder;
            _testHolder = holder;
        }

        public void Dispose() => _testHolder = _previous;
    }
}
