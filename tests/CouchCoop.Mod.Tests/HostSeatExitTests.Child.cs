using CouchCoop.Mod.Session;

// Game-free half of HostSeatExitTests: the fake seat process, kept apart so the connection test project can compile
// it without the game assemblies the exit-patch tests need.
internal static partial class HostSeatExitTests
{
    internal sealed class Child(int slot, int? processId = null) : IHeadlessProcess, IHeadlessProcessExitSignal
    {
        private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Set by the exit-patch tests only; the connection test project compiles this file without them.
#pragma warning disable CS0649
        public Action? OnSignal, OnWait, OnKill;
        public bool ExitOnSignal, ThrowOnSignal, IgnoreWaitCancellation, CancelWaitImmediately, SurvivesKill;
#pragma warning restore CS0649
        public int Signals, Kills, HostExitKills, Disposals;
        public CancellationToken WaitToken;
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Id => processId ?? 20000 + slot;
        public int ExitCode => 0;
        public bool HasExited => _exit.Task.IsCompleted;
        public bool RequestGracefulStop()
        {
            Signals++;
            OnSignal?.Invoke();
            if (ThrowOnSignal) throw new IOException("stop signal unavailable");
            if (ExitOnSignal) _exit.TrySetResult();
            return false;
        }
        public Task WaitForExitAsync(CancellationToken cancellationToken)
        {
            OnWait?.Invoke();
            WaitToken = cancellationToken;
            if (CancelWaitImmediately) return Task.FromCanceled(new CancellationToken(canceled: true));
            return IgnoreWaitCancellation ? _exit.Task : _exit.Task.WaitAsync(cancellationToken);
        }
        public void Kill() { Kills++; OnKill?.Invoke(); if (!SurvivesKill) _exit.TrySetResult(); }
        public void KillForHostExit() { HostExitKills++; Kill(); }
        public void Exit() => _exit.TrySetResult();
        public void Dispose() { Disposals++; Disposed.TrySetResult(); }
    }
}
