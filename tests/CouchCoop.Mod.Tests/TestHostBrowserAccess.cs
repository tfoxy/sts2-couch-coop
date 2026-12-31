using CouchCoop.Mod.Contracts;

// Explicit synthetic game state for server tests; production always uses the game-backed monitor.
internal sealed class TestHostBrowserAccess(bool allowed = true) : IHostBrowserAccess
{
    private HostBrowserAccessState _state = new(allowed, allowed ? "allowed" : "outside-multiplayer", 1);
    public HostBrowserAccessState State => Volatile.Read(ref _state);
    public long InputGeneration => State.Generation;
    public event Action<HostBrowserAccessState>? Changed;
    public bool Started { get; private set; }
    public int StartCount { get; private set; }
    public int StopCount { get; private set; }
    public bool ListenerPresentAtStart { get; private set; }
    public int ListenerCount => Changed?.GetInvocationList().Length ?? 0;
    public Action? OnStart { get; set; }
    public void Start()
    {
        Started = true;
        StartCount++;
        ListenerPresentAtStart = ListenerCount > 0;
        OnStart?.Invoke();
    }
    public void Stop() { if (Started) StopCount++; Started = false; }
    public void Dispose() => Stop();
    public bool IsAllowed(long generation) => State is { Allowed: true } state && state.Generation == generation;
    public void Set(bool allowed, string reason = "menu-open")
    {
        var hard = !allowed && reason != HostBrowserAccessReasons.Transition;
        var next = new HostBrowserAccessState(allowed, allowed ? "allowed" : reason, State.Generation + 1,
            State.SceneResetGeneration + (hard ? 1 : 0));
        Volatile.Write(ref _state, next);
        Changed?.Invoke(next);
    }
    // Access was lost and given back before any listener heard of it, so only the grant has moved.
    public void Regrant() => Volatile.Write(ref _state, State with { Generation = State.Generation + 2 });
}
