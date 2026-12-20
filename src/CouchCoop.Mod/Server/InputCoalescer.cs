using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Diagnostics;

namespace CouchCoop.Mod.Server;

// Per-connection FIFO that coalesces adjacent unacknowledged tails to keep motion and wheel runs from backing up
// the game thread. Acked inputs stay queued so their request ids survive until injection, and the caller holds the lock.
internal sealed class InputCoalescer
{
    private readonly LinkedList<BrowserInputRequestEnvelope> _queue = new();

    public bool HasPending => _queue.First is not null;
    public int Count => _queue.Count;

    // The largest merged `count` this will build. Matches spirectl's own ReadWheelCount clamp, so the host never
    // hands the game thread a message it would only truncate anyway.
    internal const int MaxWheelCount = 20;

    public bool Enqueue(BrowserInputRequestEnvelope input, SeatLatProbe? probe = null)
    {
        if (_queue.Last is { } tail && tail.Value.Ack != true)
        {
            if (CanReplaceHover(tail.Value, input))
            {
                probe?.Enqueued(input, tail.Value);
                tail.Value = input;
                return false;
            }
            if (TryMergeWheel(tail.Value, input, out var merged))
            {
                probe?.Enqueued(input, tail.Value);
                tail.Value = merged;
                return false;
            }
        }
        _queue.AddLast(input);
        probe?.Enqueued(input);
        return true;
    }

    public bool WouldCoalesce(BrowserInputRequestEnvelope input)
        => _queue.Last is { } tail && tail.Value.Ack != true
            && (CanReplaceHover(tail.Value, input) || TryMergeWheel(tail.Value, input, out _));

    private static bool CanReplaceHover(BrowserInputRequestEnvelope tail, BrowserInputRequestEnvelope next)
        => IsHover(next) && IsHover(tail) && tail.PresentationEpoch == next.PresentationEpoch
            && tail.PresentationRevision == next.PresentationRevision
            && tail.AccessGeneration == next.AccessGeneration && tail.InputGeneration == next.InputGeneration
            && tail.WatchEpoch == next.WatchEpoch;

    // WHEEL RUN MERGE. A wheel notch is a QUANTITY, not an edge: N consecutive same-direction ticks at the
    // same point are exactly one tick repeated N times, and the host injects strictly one queued message per
    // game-thread turn — so a fast scroll used to arrive as a visible trickle. Two ADJACENT wheel clicks fold into one
    // carrying their summed `count`.
    //
    // Adjacency is the whole safety argument: anything else in the stream (a hover, a press, a release, a key) is
    // appended as its own node, so a run can only form out of ticks with NOTHING between them — which means the cursor
    // provably did not move between them (a move would have enqueued a hover) and both ticks would have hit the same
    // control. Direction must match (opposite ticks cancel in the game but not in a count), and both must be FULL
    // clicks: a press/release is an edge whose repetition would desync the host's held-button state.
    private static bool TryMergeWheel(
        BrowserInputRequestEnvelope tail,
        BrowserInputRequestEnvelope next,
        out BrowserInputRequestEnvelope merged)
    {
        merged = next;
        if (tail.PresentationEpoch != next.PresentationEpoch || tail.PresentationRevision != next.PresentationRevision
            || tail.AccessGeneration != next.AccessGeneration || tail.InputGeneration != next.InputGeneration
            || tail.WatchEpoch != next.WatchEpoch
            || !IsFullWheelClick(tail) || !IsFullWheelClick(next)
            || tail.TapEcho is not null) // Merging would discard the first click's tag.
        {
            return false;
        }

        if (!string.Equals(tail.Button, next.Button, StringComparison.Ordinal))
        {
            return false;
        }

        var total = Math.Max(1, tail.Count ?? 1) + Math.Max(1, next.Count ?? 1);
        if (total > MaxWheelCount)
        {
            return false; // leave the full tail in place and start a new run — never silently drop ticks
        }

        // Keep the NEWEST message (its requestId/coordinates), carrying the run's total.
        merged = next with { Count = total };
        return true;
    }

    private static bool IsFullWheelClick(BrowserInputRequestEnvelope input)
        => string.Equals(input.Kind, BrowserInputKinds.Click, StringComparison.Ordinal)
            && input.Pressed is null
            && (string.Equals(input.Button, "wheel-up", StringComparison.OrdinalIgnoreCase)
                || string.Equals(input.Button, "wheel-down", StringComparison.OrdinalIgnoreCase));

    // Remove and return the next input to inject, or null when the queue is empty.
    public BrowserInputRequestEnvelope? Take()
    {
        if (_queue.First is not { } head)
        {
            return null;
        }

        _queue.RemoveFirst();
        return head.Value;
    }

    private static bool IsHover(BrowserInputRequestEnvelope input)
        => string.Equals(input.Kind, BrowserInputKinds.Hover, StringComparison.Ordinal);
}

internal sealed class BoundedInputQueue(int capacity = 256)
{
    private readonly object _gate = new();
    private readonly InputCoalescer _queue = new();
    private readonly SemaphoreSlim _capacity = new(capacity, capacity);

    public async Task EnqueueAsync(
        BrowserInputRequestEnvelope input, CancellationToken cancellationToken, SeatLatProbe? probe = null)
    {
        lock (_gate)
        {
            if (_queue.WouldCoalesce(input))
            {
                _queue.Enqueue(input, probe);
                return;
            }
        }

        await _capacity.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            if (!_queue.Enqueue(input, probe)) _capacity.Release();
        }
    }

    public BrowserInputRequestEnvelope? Take()
    {
        lock (_gate)
        {
            var input = _queue.Take();
            if (input is not null) _capacity.Release();
            return input;
        }
    }
}
