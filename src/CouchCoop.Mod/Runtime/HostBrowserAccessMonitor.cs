using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Runtime;

internal enum HostBrowserAccessSignal { Refresh, Transition, ProtectedMenu, Unsafe, RootSceneChanged }

internal readonly record struct HostBrowserAccessFacts(GateFacts? Gates, bool ScreenAvailable,
    bool InTransition, bool ProtectedMenuOpen, bool MainMenuOpen = false);

/// <summary>Revokes synchronously at unsafe boundaries; ordinary notifications only refresh deferred facts.</summary>
public sealed class HostBrowserAccessMonitor : IHostBrowserAccess
{
    private readonly object _gate = new();
    private readonly Func<Action<HostBrowserAccessSignal>, IDisposable?> _subscribe;
    private readonly Func<HostBrowserAccessFacts> _readFacts;
    private readonly Func<CouchPlayMode> _readMode;
    private readonly Action<Action, Action> _schedule;
    private readonly Action _cancelInjectedInput;
    private HostBrowserAccessState _state = new(false, HostBrowserAccessReasons.Unavailable, 0);
    private long _inputGeneration;
    private IDisposable? _subscription;
    private bool _started;
    private bool _disposed;
    private bool _pending;
    private long _scheduleId;
    private long _lifetime;
    private long _signalVersion;
    private bool _signalsAvailable;
    private bool _cancellationFailed;
    private bool _lastAllowedSolo;

    /// <summary>Install lifecycle hooks before a browser can connect; performs no game reads or subscriptions.</summary>
    public static bool Prepare()
    {
        if (!CouchCoopMod.EngineAvailable) return false;
        try { return HostBrowserAccessHooks.Prepare(); }
        catch (Exception exception) { Report("prepare", exception); return false; }
    }

    internal sealed record Source(Func<Action, IDisposable?> Subscribe, Func<HostBrowserAccessFacts> ReadFacts,
        Action<Action, Action> Schedule, Func<CouchPlayMode>? ReadMode = null);
    internal static Func<Source>? SourceFactoryOverride { get; set; }

    public HostBrowserAccessMonitor(Action cancelInjectedInput)
    {
        _readMode = () => CouchPlayModeStore.Current;
        if (SourceFactoryOverride is { } factory)
        {
            var testSource = factory();
            _subscribe = signal => testSource.Subscribe(() => signal(HostBrowserAccessSignal.Unsafe));
            _readFacts = testSource.ReadFacts;
            _readMode = testSource.ReadMode ?? _readMode;
            _schedule = testSource.Schedule;
            _cancelInjectedInput = cancelInjectedInput;
            return;
        }
        var source = new HostBrowserAccessGameSource();
        _subscribe = source.Subscribe;
        _readFacts = source.ReadFacts;
        _schedule = GameNextFrame.Schedule;
        _cancelInjectedInput = cancelInjectedInput;
    }

    internal HostBrowserAccessMonitor(Func<Action<HostBrowserAccessSignal>, IDisposable?> subscribe, Func<HostBrowserAccessFacts> readFacts,
        Action<Action, Action> schedule, Action cancelInjectedInput, Func<CouchPlayMode>? readMode = null)
    {
        _subscribe = subscribe;
        _readFacts = readFacts;
        _readMode = readMode ?? (() => CouchPlayModeStore.Current);
        _schedule = schedule;
        _cancelInjectedInput = cancelInjectedInput;
    }

    public HostBrowserAccessState State => Volatile.Read(ref _state);
    public long InputGeneration => Volatile.Read(ref _inputGeneration);
    public event Action<HostBrowserAccessState>? Changed;
    public bool IsAllowed(long generation) => State is { Allowed: true } state && state.Generation == generation;

    public void Start()
    {
        long lifetime;
        lock (_gate)
        {
            if (_started || _disposed) return;
            _started = true;
            lifetime = ++_lifetime;
        }

        ModeSubscription? subscription = null;
        try
        {
            Action<CouchPlayMode> changed = _ => Wake(lifetime, HostBrowserAccessSignal.Refresh);
            CouchPlayModeStore.Changed += changed;
            try { subscription = new ModeSubscription(_subscribe(signal => Wake(lifetime, signal)), changed); }
            catch { CouchPlayModeStore.Changed -= changed; throw; }
        }
        catch (Exception exception) { Report("subscribe", exception); }
        lock (_gate)
        {
            if (_started && _lifetime == lifetime)
            {
                _subscription = subscription;
                _signalsAvailable = subscription?.SignalsAvailable == true;
                subscription = null;
            }
        }
        try { subscription?.Dispose(); }
        catch (Exception exception) { Report("detach", exception); }
        Wake(lifetime, HostBrowserAccessSignal.Refresh);
    }

    private void Wake(long lifetime, HostBrowserAccessSignal signal)
    {
        HostBrowserAccessState? next = null;
        bool cancel;
        bool schedule;
        long token = 0;
        lock (_gate)
        {
            if (!_started || _lifetime != lifetime) return;
            ++_signalVersion;
            var retireInput = false;
            if (signal != HostBrowserAccessSignal.Refresh)
            {
                var mode = _readMode();
                // EveryScreen keeps the view but retires input at known screen boundaries.
                if (mode == CouchPlayMode.EveryScreen)
                {
                    retireInput = _state.Allowed
                        && signal is HostBrowserAccessSignal.Transition or HostBrowserAccessSignal.RootSceneChanged;
                    signal = HostBrowserAccessSignal.Refresh;
                }
                else if (signal != HostBrowserAccessSignal.Transition && mode == CouchPlayMode.SoloScreens
                    && _state.Allowed && _lastAllowedSolo)
                {
                    signal = HostBrowserAccessSignal.Refresh;
                }
            }
            if (retireInput) Interlocked.Increment(ref _inputGeneration);
            cancel = retireInput || (signal != HostBrowserAccessSignal.Refresh && _state.Allowed) || _cancellationFailed;
            if (signal != HostBrowserAccessSignal.Refresh)
            {
                var hard = signal != HostBrowserAccessSignal.Transition;
                var reason = signal switch
                {
                    HostBrowserAccessSignal.Transition => HostBrowserAccessReasons.Transition,
                    HostBrowserAccessSignal.ProtectedMenu => HostBrowserAccessReasons.MenuOpen,
                    _ => HostBrowserAccessReasons.Unavailable,
                };
                next = AdvanceState(false, reason, hard);
            }
            schedule = !_pending;
            if (schedule) token = ++_scheduleId;
            _pending = true;
        }
        if (cancel) CancelInput();
        if (next is not null) Publish(State);
        if (!schedule) return;
        try { _schedule(() => Evaluate(lifetime, token), () => Dropped(lifetime, token)); }
        catch (Exception exception) { Dropped(lifetime, token, exception); }
    }

    private void Dropped(long lifetime, long token, Exception? exception = null)
    {
        HostBrowserAccessState next;
        bool cancel;
        lock (_gate)
        {
            if (!_started || _lifetime != lifetime || !_pending || _scheduleId != token) return;
            _pending = false;
            // Without a deferred read, even an ordinary refresh can no longer establish permission.
            cancel = _state.Allowed || _cancellationFailed;
            next = AdvanceState(false, HostBrowserAccessReasons.Unavailable, hard: true);
        }
        if (cancel) CancelInput();
        Publish(next);
        if (exception is null) CouchCoopLog.Stderr("host browser access schedule failed: next-frame post dropped");
        else Report("schedule", exception);
    }

    private void Evaluate(long lifetime, long token)
    {
        long version;
        bool readable;
        lock (_gate)
        {
            if (!_started || _lifetime != lifetime || !_pending || _scheduleId != token) return;
            _pending = false;
            version = _signalVersion;
            readable = _signalsAvailable && !_cancellationFailed;
        }
        var reason = HostBrowserAccessReasons.Unavailable;
        HostBrowserAccessFacts facts = default;
        var keepGrant = false;
        if (readable)
        {
            try
            {
                facts = _readFacts();
                var mode = _readMode();
                reason = Decide(facts, mode);
                keepGrant = mode == CouchPlayMode.EveryScreen && reason == HostBrowserAccessReasons.Unavailable;
            }
            catch (Exception exception) { Report("read", exception); }
        }
        bool cancel;
        lock (_gate)
        {
            // A signal during the read owns the next evaluation. Never publish an old allowance over it.
            if (!_started || _lifetime != lifetime || _signalVersion != version) return;
            if (_cancellationFailed) reason = HostBrowserAccessReasons.Unavailable;
            var allowed = reason == HostBrowserAccessReasons.Allowed;
            _lastAllowedSolo = allowed && !facts.MainMenuOpen && IsSolo(facts.Gates);
            if (keepGrant && !_cancellationFailed && _state.Allowed) return;
            if (_state.Allowed == allowed && _state.Reason == reason) return;
            cancel = !allowed && _state.Allowed;
            var hard = !allowed && reason != HostBrowserAccessReasons.Transition;
            AdvanceState(allowed, reason, hard);
        }
        if (cancel) CancelInput();
        Publish(State);
    }

    public void Stop()
    {
        IDisposable? subscription;
        HostBrowserAccessState next;
        bool cancel;
        lock (_gate)
        {
            if (!_started) return;
            _started = false;
            ++_lifetime;
            _pending = false;
            _signalsAvailable = false;
            _lastAllowedSolo = false;
            subscription = _subscription;
            _subscription = null;
            cancel = _state.Allowed || _cancellationFailed;
            next = AdvanceState(false, HostBrowserAccessReasons.Unavailable, hard: true);
        }
        try { subscription?.Dispose(); }
        catch (Exception exception) { Report("detach", exception); }
        if (cancel)
        {
            CancelInput();
        }
        Publish(next);
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        Stop();
    }

    private void CancelInput()
    {
        try
        {
            _cancelInjectedInput();
            lock (_gate) _cancellationFailed = false;
        }
        catch (Exception exception)
        {
            lock (_gate) _cancellationFailed = true;
            DenyUnavailable();
            Report("cancel input", exception);
        }
    }

    private void DenyUnavailable()
    {
        HostBrowserAccessState next;
        lock (_gate)
            next = AdvanceState(false, HostBrowserAccessReasons.Unavailable, hard: true);
        Publish(next);
    }

    // Called under _gate. Retire input before making the new access state visible.
    private HostBrowserAccessState AdvanceState(bool allowed, string reason, bool hard)
    {
        Interlocked.Increment(ref _inputGeneration);
        return _state = new(allowed, reason, _state.Generation + 1, _state.SceneResetGeneration + (hard ? 1 : 0));
    }

    private void Publish(HostBrowserAccessState state)
    {
        // An observer may trigger another signal. Do not deliver a stale grant to later listeners.
        foreach (var handler in Changed?.GetInvocationList() ?? [])
        {
            if (!ReferenceEquals(State, state)) return;
            try { ((Action<HostBrowserAccessState>)handler)(state); }
            catch (Exception exception) { Report("notify", exception); }
        }
    }

    private sealed class ModeSubscription(IDisposable? signals, Action<CouchPlayMode> changed) : IDisposable
    {
        internal bool SignalsAvailable => signals is not null;
        public void Dispose()
        {
            CouchPlayModeStore.Changed -= changed;
            signals?.Dispose();
        }
    }

    internal static string Decide(HostBrowserAccessFacts facts, CouchPlayMode mode)
    {
        if (facts.InTransition)
            return mode == CouchPlayMode.EveryScreen ? HostBrowserAccessReasons.Allowed : HostBrowserAccessReasons.Transition;
        if (!facts.ScreenAvailable || facts.Gates is null) return HostBrowserAccessReasons.Unavailable;
        if (mode == CouchPlayMode.EveryScreen) return HostBrowserAccessReasons.Allowed;
        // Screen identity wins over run facts that have not caught up to a return to the main menu.
        if (facts.MainMenuOpen) return HostBrowserAccessReasons.MultiplayerRequired;
        if (IsSolo(facts.Gates))
            return mode == CouchPlayMode.SoloScreens ? HostBrowserAccessReasons.Allowed : HostBrowserAccessReasons.CouchPlayOff;
        var gates = facts.Gates.Value;
        var netType = gates.RunInProgress ? gates.RunNetType : gates.CurrentLobbyNetType;
        if (netType is not (NetTypeNames.Host or NetTypeNames.Client)) return HostBrowserAccessReasons.MultiplayerRequired;
        return facts.ProtectedMenuOpen ? HostBrowserAccessReasons.MenuOpen : HostBrowserAccessReasons.Allowed;
    }

    private static bool IsSolo(GateFacts? facts)
        => facts is { } gates && (gates.RunInProgress ? gates.RunNetType : gates.CurrentLobbyNetType) == NetTypeNames.Singleplayer;

    private static void Report(string operation, Exception exception)
        => CouchCoopLog.Stderr($"host browser access {operation} failed: {exception.GetType().Name}: {exception.Message}");
}
