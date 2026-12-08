using System;
using System.Threading;

namespace CouchCoop.Mod.Session;

/// <summary>
/// Runs one action after a delay on its own background thread. Exit backstops use this rather than a timer or
/// the thread pool: pool starvation cannot delay it, and being IsBackground it never keeps the process alive on
/// its own, so if the process exit lands first the thread simply dies with it.
/// </summary>
internal static class DelayedBackgroundThread
{
    internal static void Start(string threadName, TimeSpan delay, Action action)
    {
        new Thread(() =>
        {
            Thread.Sleep(delay);
            action();
        })
        {
            IsBackground = true,
            Name = threadName,
        }.Start();
    }
}
