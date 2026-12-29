using System.Net;
using System.Text.Json;
using CouchCoop.Mod.Connections;
using CouchHost;

namespace CouchCoop.Mod.HostUi;

/// <summary>A handle of the announcer's own to the shared host library; tests stand in for it.</summary>
internal interface IAnnouncerHandle : IDisposable
{
    Status Start();
    Status Stop();
    Status Call(string request, out string response);
    Status Configure(string request, out string response) => Call(request, out response);
    event Action? HostChanged { add { } remove { } }
    long? ReadFirewall(long? previous, Action<string> log) => HostAnnouncer.ReadFirewall(this, previous, 0, log);
    Status Poll(out string? changes);
    Status Wait(uint timeoutMs);
}

/// <summary>
/// Has the shared host library announce this PC while players can join (<c>docs/host-library.md</c>,
/// "Announcing"), from one thread of its own that sleeps in the library's <c>wait</c>. Nothing polls.
/// </summary>
/// <remarks>
/// <para>
/// It ends by turning the announcing off and releasing its handle, which ends the wait. An end requested during the
/// set-up keeps it from asking to announce at all. A <c>start</c> that answers
/// <c>ok</c> made this announcer the one that started the host and its thread, so it then calls <c>stop</c> before
/// the release: the process's own holder stays, and would keep the thread for as long as the game runs. After
/// <c>started</c> somebody else started it, and <c>stop</c>, which ends it for every holder, is not this one's to
/// call. Its owner runs one announcer at a time.
/// </para>
/// <para>
/// Every library call is off the caller's thread, the first of which may load the library. Where
/// <see cref="HostLibrary"/> is unavailable, there is no handle and nothing is announced.
/// </para>
/// <para>
/// From just before it asks to announce until it has asked to stop, the address of each accepted connection goes
/// to the library as <c>connected</c>, which drops that device's trouble row. The thread above sleeps in <c>wait</c>, and <c>wait</c> holds no lock that
/// another call needs, so these calls come from one short-lived thread-pool task while there are addresses
/// queued: never from the accept loop. The end turns the announcing off first, then takes no more addresses and
/// waits for that task before it releases the handle, so every queued one reaches the library.
/// </para>
/// </remarks>
internal sealed class HostAnnouncer : IAsyncDisposable
{
    public const string ThreadName = "couch-announce";

    private const string AnnounceOn = """{"announce":true}""";
    private const string AnnounceOff = """{"announce":false}""";
    private const string StateRequest = """{"state":{}}""";

    private readonly Func<IAnnouncerHandle?> _acquire;
    private readonly Func<string>? _configure;
    private readonly Action<string> _log;
    private readonly Action<string>? _stateChanged;
    private readonly HostReachabilityWatch? _accepts;
    private readonly Action? _ended;
    private Action<IPAddress>? _sink;
    // Guards the addresses and their consumer, and is never held over a library call: the accept loop takes it.
    private readonly object _tellGate = new();
    private readonly Queue<IPAddress> _accepted = new();
    private Task _teller = Task.CompletedTask;
    private bool _telling;
    private bool _ending;
    private bool _startedHost;
    private readonly object _gate = new();
    private readonly Thread _thread;
    private readonly Lazy<Task> _end;
    private IAnnouncerHandle? _handle;
    // Set by DisposeAsync without _gate, which the set-up holds: the set-up reads it between its calls.
    private volatile bool _stopping;

    /// <param name="configure">
    /// Makes the <c>configure</c> request, which says what the announcements hold; run on the announcer's thread.
    /// Null sends none, so that a host nobody has configured opens no socket.
    /// </param>
    /// <param name="stateChanged">Given the library's state after changes and firewall requests, serially off the game thread.</param>
    /// <param name="accepts">Whose accepted connections the library is told of while announcing.</param>
    /// <param name="ended">Run at the end, after which <paramref name="stateChanged"/> is not called again.</param>
    public HostAnnouncer(
        Func<IAnnouncerHandle?> acquire,
        Func<string>? configure,
        Action<string> log,
        Action<string>? stateChanged = null,
        HostReachabilityWatch? accepts = null,
        Action? ended = null)
    {
        _acquire = acquire;
        _configure = configure;
        _log = log;
        _stateChanged = stateChanged;
        _accepts = accepts;
        _ended = ended;
        // Off the caller's thread: the library's calls can wait for its lock.
        _end = new Lazy<Task>(() => Task.Run(End));
        _thread = new Thread(Run) { IsBackground = true, Name = ThreadName };
        _thread.Start();
    }

    /// <summary>A handle from the process's library, or null when the library is unavailable.</summary>
    public static IAnnouncerHandle? FromLibrary()
    {
        var library = HostLibrary.Current;
        return library.AcquireOwn() is { } session ? new LibraryHandle(library, session) : null;
    }

    /// <summary>Whether the thread has ended within <paramref name="timeout"/>.</summary>
    internal bool Join(TimeSpan timeout) => _thread.Join(timeout);

    private void Run()
    {
        try
        {
            IAnnouncerHandle handle;
            // Held over the set-up, so that an end cannot fall between "announce on" and the handle it releases.
            lock (_gate)
            {
                if (_stopping || _acquire() is not { } acquired) return;
                handle = _handle = acquired;
                if (_stopping) return;

                var status = handle.Start();
                if (status is not (Status.Ok or Status.Started))
                {
                    _log($"host-announce off reason=start status={(int)status}");
                    return;
                }

                _startedHost = status == Status.Ok;
                if (_configure is not null && !ReportStatus("configure", handle.Configure(_configure(), out _))) return;
                if (_stopping) return;
                // Before the request, so that no connection accepted while the library announces is missed.
                _sink = address => Connected(handle, address);
                _accepts?.SendAcceptedTo(_sink);
                var announcing = false;
                try { announcing = TryCall(handle, "announce", AnnounceOn, out _); }
                finally
                {
                    if (!announcing) _accepts?.StopSendingAcceptedTo(_sink);
                }

                if (!announcing) return;
                if (_configure is not null && _accepts is not null)
                {
                    handle.HostChanged += HostChanged;
                    _accepts.Firewall.Begin(previous => handle.ReadFirewall(previous, _log), () => Task.Run(FixFirewall));
                }
            }

            // The release in End() answers Status.Handle, which is what ends this loop.
            while (handle.Wait(uint.MaxValue) == Status.Ok)
            {
                // Each change is taken, or the next wait would end at once.
                if (handle.Poll(out var changes) != Status.Ok) break;
                if (changes is null || _stateChanged is null) continue;
                lock (_gate)
                {
                    if (!_stopping && handle.Call(StateRequest, out var state) == Status.Ok) _stateChanged(state);
                }
            }
        }
        catch (Exception exception)
        {
            // An exception that leaves a thread of its own would end the game.
            _log($"host-announce failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    // A configure can forget an already unknown reading without changing the library's visible state.
    // Queue this signal independently of its waiter, so the UDP thread takes no firewall or announcer lock.
    private void HostChanged() => Task.Run(() =>
    {
        lock (_gate)
        {
            if (_stopping) return;
            try { _accepts?.Firewall.HostChanged(); }
            catch (Exception exception)
            {
                _log($"host-announce firewall read failed: {exception.GetType().Name}: {exception.Message}");
            }
        }
    });

    internal static long? ReadFirewall(IAnnouncerHandle handle, long? previous, long revision, Action<string> log)
    {
        if (previous == revision) return previous;
        if (handle.Call(StateRequest, out var state) != Status.Ok) return previous;
        using var document = JsonDocument.Parse(state);
        if (document.RootElement.GetProperty("firewall").GetProperty("busy").GetString() != "") return previous;
        var result = handle.Call("""{"firewall":"read"}""", out _);
        if (result != Status.Ok) log($"host-announce firewall read failed status={(int)result}");
        return revision;
    }

    // Order the request with state delivery and handle release. The library returns immediately, even
    // while Windows waits for consent. A retry can be ignored without a change notification, so take
    // its state once on return as well. Only the existing waiter follows subsequent changes.
    private void FixFirewall()
    {
        lock (_gate)
        {
            if (_stopping || _handle is null || _accepts is null) return;
            var firewall = _accepts.Firewall;
            try
            {
                if (_stateChanged is not null && firewall.SubmitFix() &&
                    _handle.Call("""{"firewall":"fix"}""", out _) == Status.Ok &&
                    _handle.Call(StateRequest, out var state) == Status.Ok)
                {
                    _stateChanged(state);
                    return;
                }
            }
            catch (Exception exception)
            {
                _log($"host-announce firewall fix failed: {exception.GetType().Name}: {exception.Message}");
            }
            firewall.FixFailed();
        }
    }

    /// <summary>The trouble rows of a <c>state</c> answer.</summary>
    internal static IReadOnlyList<DeviceTrouble> ReadTrouble(string state)
    {
        using var document = JsonDocument.Parse(state);
        return ReadTrouble(document.RootElement);
    }

    internal static IReadOnlyList<DeviceTrouble> ReadTrouble(JsonElement state)
    {
        if (!state.TryGetProperty("trouble", out var rows)) return [];
        return [.. rows.EnumerateArray().Select(row => new DeviceTrouble(
            row.GetProperty("address").GetString()!, row.GetProperty("code").GetString() == "refused"))];
    }

    // On the accept loop: queue, and start the one consumer unless it runs.
    private void Connected(IAnnouncerHandle handle, IPAddress address)
    {
        lock (_tellGate)
        {
            // The end waits for the consumer it found, so none starts after it.
            if (_ending) return;
            _accepted.Enqueue(address);
            if (_telling) return;
            _telling = true;
            _teller = Task.Run(() => Tell(handle));
        }
    }

    private void Tell(IAnnouncerHandle handle)
    {
        while (true)
        {
            IPAddress? address;
            lock (_tellGate)
            {
                if (!_accepted.TryDequeue(out address))
                {
                    _telling = false;
                    return;
                }
            }

            try
            {
                var status = handle.Call($$$"""{"connected":{"address":"{{{address}}}"}}""", out _);
                if (status != Status.Ok) _log($"host-announce connected failed status={(int)status}");
            }
            catch (Exception exception)
            {
                _log($"host-announce connected failed: {exception.GetType().Name}: {exception.Message}");
            }
        }
    }

    private bool TryCall(IAnnouncerHandle handle, string name, string request, out string response)
        => ReportStatus(name, handle.Call(request, out response));

    private bool ReportStatus(string name, Status status)
    {
        if (status == Status.Ok) return true;
        _log($"host-announce off reason={name} status={(int)status}");
        return false;
    }

    public ValueTask DisposeAsync()
    {
        _stopping = true;
        return new(_end.Value);
    }

    private async Task End()
    {
        IAnnouncerHandle? handle;
        // Waits for the set-up: after this, nothing turns the announcing on or attaches the sink.
        lock (_gate)
        {
            handle = _handle;
            _handle = null;
        }

        try
        {
            if (handle is not null) handle.HostChanged -= HostChanged;
            _accepts?.Firewall.End();
            // Off before the sink goes: a connection accepted while the library still announces is told.
            try
            {
                if (handle is not null) TryCall(handle, "announce", AnnounceOff, out _);
            }
            catch (Exception exception)
            {
                _log($"host-announce off failed: {exception.GetType().Name}: {exception.Message}");
            }

            if (_sink is not null) _accepts?.StopSendingAcceptedTo(_sink);

            // Nothing more is queued, and what is queued reaches the library while the handle still answers.
            Task teller;
            lock (_tellGate)
            {
                _ending = true;
                teller = _teller;
            }

            await teller.ConfigureAwait(false);
            if (handle is not null)
            {
                try
                {
                    if (_startedHost && handle.Stop() is var status && status != Status.Ok)
                        _log($"host-announce stop failed status={(int)status}");
                }
                finally { handle.Dispose(); }
            }
        }
        finally
        {
            _thread.Join();
            _ended?.Invoke();
        }
    }

    private sealed class LibraryHandle(HostLibrary library, CouchHostSession session) : IAnnouncerHandle
    {
        public Status Start() => session.Start();
        public Status Stop() => session.Stop();
        public Status Call(string request, out string response) => session.Call(request, out response);
        public Status Configure(string request, out string response) => library.ConfigureAnnouncer(session, request, out response);
        public event Action? HostChanged
        {
            add => library.HostChanged += value;
            remove => library.HostChanged -= value;
        }
        public long? ReadFirewall(long? previous, Action<string> log) => library.ReadFirewall(this, previous, log);
        public Status Poll(out string? changes) => session.Poll(out changes);
        public Status Wait(uint timeoutMs) => session.Wait(timeoutMs);
        public void Dispose() => session.Dispose();
    }
}
