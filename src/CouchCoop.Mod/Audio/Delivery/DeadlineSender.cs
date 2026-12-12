using System.Diagnostics;
using CouchCoop.MirrorProtocol.Audio;
using CouchCoop.Mod.Audio;

namespace CouchCoop.Mod.Audio.Delivery;

/// <summary>A demand-owned sender; its only wait is armed by a queued media block.</summary>
public sealed class DeadlineSender : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly List<(AudioFrame Frame, byte[] Pcm)> pending = [];
    private const int MaxQueuedBytes = 2 * 48_000 * 2 * 2 * 2;
    internal const int LaneCreditFrames = 48;
    internal const ulong LaneCreditLateUs = 60_000;
    private int queuedBytes;
    private bool disposed;
    private readonly SemaphoreSlim changed = new(0, 1);
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    private readonly Func<ulong> now;
    private readonly Func<byte[], CancellationToken, Task> send;
#if COUCHCOOP_DEV_PATHS
    private readonly long connectionId;
#endif
    private bool laneCreditArmed, laneCreditHeld;
    private long laneSent, laneAcked, laneAcks, laneHolds, laneDrops;

    internal readonly record struct CreditStats(bool Armed, long Acks, long Holds, long Drops);
    internal CreditStats Credit { get { lock (gate) return new(laneCreditArmed, laneAcks, laneHolds, laneDrops); } }

    public void ArmLaneCredit()
    {
        lock (gate) laneCreditArmed = true;
        Wake();
    }

    public bool Ack(long frames)
    {
        lock (gate)
        {
            if (!laneCreditArmed || frames < laneAcked || frames > laneSent) return false;
            laneAcked = frames;
            laneAcks++;
            if (laneSent - laneAcked < LaneCreditFrames) laneCreditHeld = false;
        }
        Wake();
        return true;
    }

    public DeadlineSender(Func<byte[], CancellationToken, Task> send, Func<ulong>? clock = null, long connectionId = 0)
    {
        this.send = send;
#if COUCHCOOP_DEV_PATHS
        this.connectionId = connectionId;
#endif
        now = clock ?? HostMicroseconds;
        worker = Task.Run(RunAsync);
    }

    public static ulong HostMicroseconds()
    {
        ulong ticks = (ulong)Stopwatch.GetTimestamp(), frequency = (ulong)Stopwatch.Frequency;
        return ticks / frequency * 1_000_000 + ticks % frequency * 1_000_000 / frequency;
    }
    internal int Queued { get { lock (gate) return pending.Count; } }

    [Conditional("COUCHCOOP_DEV_PATHS")]
    private void Trace(string stage, AudioFrame frame, ulong? timestamp = null)
    {
#if COUCHCOOP_DEV_PATHS
        if (!AudioDiagnostics.Enabled || (frame.Kind == AudioFrameKind.Lane && frame.BlockIndex % 64 != 0)) return;
        AudioDiagnostics.Trace(new AudioDiagnostics.Mark(stage, timestamp ?? AudioDiagnostics.NowUs(),
            Conn: connectionId, Stream: frame.StreamId, Lane: (int)frame.Lane,
            Block: frame.BlockIndex, DueUs: frame.DueUs, SentUs: frame.SentUs));
#endif
    }

    public void Enqueue(AudioFrame frame, byte[] pcm)
    {
        lock (gate)
        {
            if (disposed || stop.IsCancellationRequested) return;
            pending.Add((frame, pcm));
            Trace("deadline-enqueue", frame);
            queuedBytes += pcm.Length + AudioFrame.HeaderSize;
            pending.Sort((a, b) => a.Frame.DueUs.CompareTo(b.Frame.DueUs));
            // A stalled receiver cannot pin more than two seconds of media. Prefer preserving
            // first-sight takes over the oldest continuous-lane block.
            while (pending.Count > 1 && (queuedBytes > MaxQueuedBytes ||
                pending[^1].Frame.DueUs - pending[0].Frame.DueUs > 2_000_000))
            {
                int victim = pending.FindIndex(x => x.Frame.Kind == AudioFrameKind.Lane);
                queuedBytes -= pending[victim < 0 ? 0 : victim].Pcm.Length + AudioFrame.HeaderSize;
                Trace("deadline-drop", pending[victim < 0 ? 0 : victim].Frame);
                pending.RemoveAt(victim < 0 ? 0 : victim);
            }
        }
        Wake();
    }

    private async Task RunAsync()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                (AudioFrame Frame, byte[] Pcm) next;
                int index = 0;
                ulong current;
                lock (gate)
                {
                    current = now();
                    if (laneCreditArmed)
                    {
                        index = CreditNext(current);
                        if (index >= 0 && pending.Count > 0 && pending[index].Frame.Kind == AudioFrameKind.Lane &&
                            pending[index].Frame.DueUs <= current + 100_000) laneSent++;
                    }
                    next = index < 0 || pending.Count == 0 ? default : pending[index];
                    if (next.Pcm is not null && next.Frame.DueUs <= current + 100_000)
                    {
                        pending.RemoveAt(index);
                        queuedBytes -= next.Pcm.Length + AudioFrame.HeaderSize;
                        Trace("deadline-dequeue", next.Frame);
                    }
                }
                if (next.Pcm is null) { await changed.WaitAsync(stop.Token).ConfigureAwait(false); continue; }
                if (next.Frame.DueUs > current + 100_000)
                {
                    var delay = TimeSpan.FromMicroseconds(Math.Min(next.Frame.DueUs - current - 100_000, 2_000_000));
                    await changed.WaitAsync(delay, stop.Token).ConfigureAwait(false);
                    continue;
                }
                var stamped = next.Frame with { SentUs = now() };
                Trace("deadline-stamp", stamped, stamped.SentUs);
                await send(stamped.Encode(next.Pcm), stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    // Acknowledgements wake the sender; a full window never needs a timed retry.
    private int CreditNext(ulong current)
    {
        int dropped = 0;
#if COUCHCOOP_DEV_PATHS
        AudioFrame first = default;
#endif
        while (pending.Count > 0 && pending[0].Frame.Kind == AudioFrameKind.Lane &&
            current > pending[0].Frame.DueUs && current - pending[0].Frame.DueUs > LaneCreditLateUs)
        {
#if COUCHCOOP_DEV_PATHS
            if (dropped == 0) first = pending[0].Frame;
#endif
            dropped++;
            queuedBytes -= pending[0].Pcm.Length + AudioFrame.HeaderSize;
            pending.RemoveAt(0);
        }
        if (dropped > 0)
        {
            laneDrops += dropped;
#if COUCHCOOP_DEV_PATHS
            if (AudioDiagnostics.Enabled)
                AudioDiagnostics.Trace(new AudioDiagnostics.Mark("lane-credit-drop", AudioDiagnostics.NowUs(),
                    Conn: connectionId, Lane: (int)first.Lane, Block: first.BlockIndex, Depth: dropped));
#endif
        }
        if (laneSent - laneAcked < LaneCreditFrames) return 0;
        if (!laneCreditHeld)
        {
            int lanes = 0;
            foreach (var item in pending) if (item.Frame.Kind == AudioFrameKind.Lane) lanes++;
            if (lanes > 0)
            {
                laneCreditHeld = true;
                laneHolds++;
#if COUCHCOOP_DEV_PATHS
                if (AudioDiagnostics.Enabled)
                    AudioDiagnostics.Trace(new AudioDiagnostics.Mark("lane-credit-hold", AudioDiagnostics.NowUs(),
                        Conn: connectionId, Depth: lanes));
#endif
            }
        }
        // First-sight takes keep flowing even while continuous lanes wait for credit.
        return pending.FindIndex(item => item.Frame.Kind != AudioFrameKind.Lane);
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate) disposed = true;
        stop.Cancel();
        Wake();
        try { await worker.ConfigureAwait(false); } catch (Exception) { /* connection teardown */ }
        AudioDiagnostics.FlushFinal();
        stop.Dispose();
        changed.Dispose();
    }

    private void Wake()
    {
        try { changed.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }
}
