using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Extensions;

/// <summary>
/// Something that happened in this process. The fields are BCL types only, and none holds an address: a failure is
/// its code, and a listener that wants the rest asks <c>ConnectionRegistry.BuildReport</c>.
/// </summary>
internal abstract record HostEvent(DateTimeOffset At);

/// <summary>A device's attempt completed. Exactly one <see cref="PlayerLeft"/> follows.</summary>
internal sealed record PlayerConnected(DateTimeOffset At, Guid ConnectionId, string? PlayerName) : HostEvent(At);

/// <summary>A device's attempt failed before it ever completed.</summary>
internal sealed record PlayerJoinFailed(DateTimeOffset At, Guid ConnectionId, string? PlayerName, string Code) : HostEvent(At);

/// <summary>An attempt that had completed ended.</summary>
internal sealed record PlayerLeft(DateTimeOffset At, Guid ConnectionId, string? PlayerName) : HostEvent(At);

/// <summary>
/// This process's stream failed: a seat's, or the host's for its own view. One stream serves several pages, so no
/// connection is named.
/// </summary>
internal sealed record StreamStopped(DateTimeOffset At, bool IsSeat, string Reason) : HostEvent(At);

/// <summary>
/// The process's host events. Listeners run one at a time and in order on a thread-pool task, never on the caller's
/// thread, so a caller may raise under its own lock. Never link this file into the hot-reload assembly: a second
/// copy would have its own listeners.
/// </summary>
internal sealed class HostEvents(Action<string>? log = null)
{
    internal const int Capacity = 256;
    public static HostEvents Shared { get; } = new();

    private readonly object _gate = new();
    private readonly Action<string> _log = log ?? CouchCoopLog.Warn;
    private readonly Queue<HostEvent> _queue = new();
    private Subscription[] _subscriptions = [];
    private Task? _reader;
    private bool _droppedLogged;

    internal int Queued { get { lock (_gate) return _queue.Count; } }
    internal bool Delivering { get { lock (_gate) return _reader is not null; } }

    public IDisposable Subscribe(Action<HostEvent> listener)
    {
        var subscription = new Subscription(this, listener);
        lock (_gate) _subscriptions = [.. _subscriptions, subscription];
        return subscription;
    }

    internal void Raise(HostEvent raised)
    {
        var firstDrop = false;
        lock (_gate)
        {
            if (_subscriptions.Length == 0) return;
            if (_queue.Count == Capacity)
            {
                _queue.Dequeue();
                firstDrop = !_droppedLogged;
                _droppedLogged = true;
            }
            _queue.Enqueue(raised);
            // The reader lives only while there is something to deliver.
            _reader ??= Task.Run(Deliver);
        }
        if (firstDrop) _log($"host events: more than {Capacity} are waiting for a listener; the oldest are dropped");
    }

    private void Deliver()
    {
        while (true)
        {
            HostEvent? next;
            Subscription[] subscriptions;
            lock (_gate)
            {
                if (!_queue.TryDequeue(out next))
                {
                    _reader = null;
                    return;
                }
                subscriptions = _subscriptions;
            }
            foreach (var subscription in subscriptions)
            {
                try { subscription.Listener(next); }
                catch (Exception exception)
                {
                    _log($"host events: a listener failed on {next.GetType().Name}: {exception.GetType().Name}: {exception.Message}");
                }
            }
        }
    }

    private void Unsubscribe(Subscription subscription)
    {
        lock (_gate)
        {
            _subscriptions = _subscriptions.Where(other => other != subscription).ToArray();
            if (_subscriptions.Length == 0) _queue.Clear();
        }
    }

    private sealed class Subscription(HostEvents owner, Action<HostEvent> listener) : IDisposable
    {
        public Action<HostEvent> Listener { get; } = listener;
        public void Dispose() => owner.Unsubscribe(this);
    }
}
