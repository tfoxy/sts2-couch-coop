using CouchCoop.Mod;
using CouchCoop.Mod.Runtime;

internal static class GameNextFrameDropTests
{
    internal static async Task RunAsync()
    {
        var engine = CouchCoopMod.EngineAvailable;
        var source = GameMainThread.Source;
        var log = ZeroClientGuard.LogSink;
        try
        {
            ZeroClientGuard.LogSink = _ => { };
            CouchCoopMod.EngineAvailable = true;
            await CheckPostAsync("refused", new(() => Task.FromResult(false)), expectedDrops: 1);
            await CheckPostAsync("faulted", new(() => Task.FromException<bool>(new IOException("fake post fault"))), expectedDrops: 1);
            await CheckPostAsync("canceled", new(() => Task.FromCanceled<bool>(new CancellationToken(true))), expectedDrops: 1);
            await CheckPostAsync("admitted", new(() => Task.FromResult(true)), expectedDrops: 0);
            await RefusedFrameRegistrationAsync();
            await SynchronousPostFailureAsync();
            CouchCoopMod.EngineAvailable = false;
            await NoEngineRunsWorkAsync();
        }
        finally
        {
            CouchCoopMod.EngineAvailable = engine;
            GameMainThread.Source = source;
            ZeroClientGuard.LogSink = log;
        }
        Console.WriteLine("GameNextFrameDropTests: 7 cases passed.");
    }

    private static async Task CheckPostAsync(string label, FakeMainThread source, int expectedDrops)
    {
        GameMainThread.Source = source;
        var dropCalls = 0;
        var workCalls = 0;
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GameNextFrame.Schedule(() => Interlocked.Increment(ref workCalls), () =>
        {
            Interlocked.Increment(ref dropCalls);
            dropped.TrySetResult();
        });
        if (expectedDrops != 0) await dropped.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(50);
        Expect(source.Posts == 1 && Volatile.Read(ref workCalls) == 0 && Volatile.Read(ref dropCalls) == expectedDrops,
            $"{label} post reports {expectedDrops} drop(s) without running work");
    }

    private static async Task RefusedFrameRegistrationAsync()
    {
        var armFrame = GameNextFrame.ArmFrameOverride;
        var registrations = 0;
        try
        {
            GameNextFrame.ArmFrameOverride = _ =>
            {
                ++registrations;
                return false;
            };
            await CheckPostAsync("refused frame registration", new FakeMainThread(), expectedDrops: 1);
            Expect(registrations == 1, "the posted action attempted frame registration once");
        }
        finally { GameNextFrame.ArmFrameOverride = armFrame; }
    }

    private static async Task SynchronousPostFailureAsync()
    {
        var failure = new IOException("fake synchronous post failure");
        GameMainThread.Source = new FakeMainThread(() => throw failure);
        var dropCalls = 0;
        var threw = false;
        try { GameNextFrame.Schedule(() => { }, () => Interlocked.Increment(ref dropCalls)); }
        catch (IOException exception) when (ReferenceEquals(exception, failure)) { threw = true; }
        await Task.Delay(50);
        Expect(threw && Volatile.Read(ref dropCalls) == 0, "synchronous failure propagates without reporting a drop");
    }

    private static async Task NoEngineRunsWorkAsync()
    {
        var source = new FakeMainThread(() => throw new InvalidOperationException("unexpected dispatch"));
        GameMainThread.Source = source;
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dropCalls = 0;
        GameNextFrame.Schedule(() => ran.TrySetResult(), () => Interlocked.Increment(ref dropCalls));
        await ran.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(50);
        Expect(source.Posts == 0 && Volatile.Read(ref dropCalls) == 0, "no-engine work runs without dispatch or a drop");
    }

    private sealed class FakeMainThread(Func<Task<bool>>? result = null) : IGameMainThread
    {
        internal int Posts;
        public T Invoke<T>(Func<T> action) => throw new InvalidOperationException("unexpected synchronous dispatch");
        public Task<T> InvokeAsync<T>(Func<Task<T>> action)
        {
            ++Posts;
            return result is null ? action() : (Task<T>)(object)result();
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("GameNextFrameDropTests: " + message);
    }
}
