namespace CouchCoop.Mod.Connections;

/// <summary>Process-wide, bounded device detection. Only the worker runs the parser.</summary>
internal sealed class ConnectionDeviceLabelLookup
{
    public static ConnectionDeviceLabelLookup Shared { get; } = new();
    private const int Capacity = 32;
    private const int ParseBudgetPerWindow = 16;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private readonly Func<string, (string? Label, ConnectionDeviceKind Kind)> _parse;
    private readonly Dictionary<string, PendingLabel> _labels = new(StringComparer.Ordinal);
    private readonly Queue<(string UserAgent, PendingLabel Pending)> _queue = new();
    private Task? _worker;
    private long _windowStart;
    private int _parses;

    internal ConnectionDeviceLabelLookup(TimeProvider? time = null, Func<string, string?>? parse = null)
    {
        _time = time ?? TimeProvider.System;
        _parse = parse is null ? ConnectionDeviceLabel.Detect : agent => (parse(agent), ConnectionDeviceKind.Unknown);
        _windowStart = _time.GetTimestamp();
    }

    // An opaque identity for a pending lookup. Consumers retain it only in their own bounded rows.
    internal sealed class PendingLabel
    {
        internal string? Label;
        internal ConnectionDeviceKind Kind;
        internal bool Complete;
        internal readonly HashSet<Action<PendingLabel, string?>> Observers = [];
    }

    /// <summary>
    /// Return a cached label, or register for completion. Hold the consumer's row lock across this call and
    /// insertion of the pending identity: the worker delivers outside the lookup lock, under that row lock.
    /// One observer per consumer and agent suffices, even for arbitrarily many arrivals with the same agent.
    /// </summary>
    internal string? Resolve(string? userAgent, Action<PendingLabel, string?> completed, out PendingLabel? pending)
        => Resolve(userAgent, completed, out pending, out _);

    internal string? Resolve(string? userAgent, Action<PendingLabel, string?> completed, out PendingLabel? pending,
        out ConnectionDeviceKind kind)
    {
        pending = null;
        kind = ConnectionDeviceKind.Unknown;
        if (string.IsNullOrWhiteSpace(userAgent) || userAgent.Length > 2048) return null;
        lock (_gate)
        {
            if (_labels.TryGetValue(userAgent, out var cached))
            {
                if (cached.Complete)
                {
                    kind = cached.Kind;
                    return cached.Label;
                }
                pending = cached;
                pending.Observers.Add(completed);
                return null;
            }

            RefreshBudgetLocked();
            if (_parses >= ParseBudgetPerWindow) return null;

            if (_labels.Count >= Capacity)
            {
                // Pending agents must survive eviction, or the same input could be queued twice.
                foreach (var key in _labels.Where(pair => pair.Value.Complete).Select(pair => pair.Key).ToArray())
                    _labels.Remove(key);
                if (_labels.Count >= Capacity) return null;
            }

            _parses++;
            pending = new PendingLabel();
            pending.Observers.Add(completed);
            _labels.Add(userAgent, pending);
            _queue.Enqueue((userAgent, pending));
            _worker ??= Task.Run(Drain);
            return null;
        }
    }

    private void RefreshBudgetLocked()
    {
        var now = _time.GetTimestamp();
        if (_time.GetElapsedTime(_windowStart, now) < Window) return;
        _windowStart = now;
        // Waiting parses still consume the new window's budget. A slow parser cannot cause a burst of
        // work from several expired windows when it finally finishes.
        _parses = _queue.Count;
    }

    // Used by tests to await both parsing and delivery, without a timer or repeated reads.
    internal Task WhenIdle()
    {
        lock (_gate) return _worker ?? Task.CompletedTask;
    }

    private void Drain()
    {
        while (true)
        {
            (string userAgent, PendingLabel pending) work;
            lock (_gate)
            {
                RefreshBudgetLocked();
                if (!_queue.TryDequeue(out work))
                {
                    _worker = null;
                    return;
                }
            }

            string? label;
            try { (label, work.pending.Kind) = _parse(work.userAgent); }
            catch { label = null; }

            Action<PendingLabel, string?>[] observers;
            lock (_gate)
            {
                work.pending.Label = label;
                work.pending.Complete = true;
                observers = work.pending.Observers.ToArray();
                work.pending.Observers.Clear();
            }
            foreach (var observer in observers)
            {
                try { observer(work.pending, label); }
                catch { /* Keep delivering labels if an observer fails. */ }
            }
        }
    }
}
