using System.Collections.Concurrent;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;

internal sealed class TestHostBrowserAccessEveryScreen : IDisposable
{
    internal static readonly HostBrowserAccessFacts Fade = new(null, false, true, false);
    internal static readonly HostBrowserAccessFacts Run = new(new GateFacts(true, null, NetTypeNames.Singleplayer), true, false, false);

    private readonly ConcurrentQueue<Action> _pending = new();
    private HostBrowserAccessFacts _facts = new(new GateFacts(false, null, null), true, false, false, true);
    private Action<HostBrowserAccessSignal>? _wake;

    internal HostBrowserAccessMonitor Monitor { get; }

    internal TestHostBrowserAccessEveryScreen(Action cancelInput)
    {
        Monitor = new HostBrowserAccessMonitor(wake =>
        {
            _wake = wake;
            return new CallbackCancellation(() => _wake = null);
        }, () => _facts, (work, _) => _pending.Enqueue(work), cancelInput, () => CouchPlayMode.EveryScreen);
    }

    internal void Signal(HostBrowserAccessSignal signal, HostBrowserAccessFacts? facts = null)
    {
        if (facts is { } next) _facts = next;
        (_wake ?? throw new InvalidOperationException("No host access watcher is subscribed."))(signal);
        Flush();
    }

    internal void Flush()
    {
        while (_pending.TryDequeue(out var work)) work();
    }

    public void Dispose() => Monitor.Dispose();

    private sealed class CallbackCancellation(Action cancel) : IDisposable
    {
        public void Dispose() => cancel();
    }
}
