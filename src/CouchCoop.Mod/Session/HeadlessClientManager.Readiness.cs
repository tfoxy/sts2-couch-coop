using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices;
using CouchCoop.Mod.Connections;

namespace CouchCoop.Mod.Session;

/// <summary>
/// Abstraction over a spawned headless game process. Exists so the slot-allocation / dedup / reuse /
/// release bookkeeping in <see cref="HeadlessClientManager"/> can be unit-tested with fakes instead of
/// spawning real game processes. <see cref="HeadlessClientManager.TryCreate"/> uses the real
/// <see cref="OsHeadlessProcess"/> implementation.
/// </summary>
public interface IHeadlessProcess
{
    int Id { get; }
    bool HasExited { get; }
    int ExitCode { get; }

    /// <summary>
    /// Ask the process to shut down cleanly (Linux: SIGTERM). This lets the headless run its normal
    /// teardown — crucially an ENet disconnect/leave — so the host's netcode drops the peer and no
    /// phantom lobby player is left behind. Returns true if the signal was delivered.
    /// </summary>
    bool RequestGracefulStop();

    /// <summary>Forcibly terminate the process and its children (Linux: SIGKILL). Used as a fallback.</summary>
    void Kill();

    void Dispose();
}

internal interface IHeadlessProcessExitSignal
{
    Task WaitForExitAsync(CancellationToken cancellationToken);
    void KillForHostExit() => ((IHeadlessProcess)this).Kill();
}

public sealed partial class HeadlessClientManager
{
    /// <summary>
    /// Parses a finite number of seconds and clamps it to the supported range. Missing or malformed input uses
    /// <see cref="DefaultSeatReadyTimeoutSeconds"/>.
    /// </summary>
    internal static TimeSpan ParseSeatReadyTimeout(string? raw)
        => ParseSeatTimeout(raw, DefaultSeatReadyTimeoutSeconds);

    /// <summary>Uses the readiness parsing rules with <see cref="DefaultSeatContactTimeoutSeconds"/>.</summary>
    internal static TimeSpan ParseSeatContactTimeout(string? raw)
        => ParseSeatTimeout(raw, DefaultSeatContactTimeoutSeconds);

    private static TimeSpan ParseSeatTimeout(string? raw, double fallbackSeconds)
    {
        if (string.IsNullOrWhiteSpace(raw)
            || !double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || !double.IsFinite(seconds))
        {
            return TimeSpan.FromSeconds(fallbackSeconds);
        }

        return TimeSpan.FromSeconds(
            Math.Clamp(seconds, MinSeatReadyTimeoutSeconds, MaxSeatReadyTimeoutSeconds));
    }


    // Read the override for each wait so a manager need not keep a stale value.
    private static TimeSpan SeatReadyTimeout
        => ParseSeatReadyTimeout(Environment.GetEnvironmentVariable(SeatReadyTimeoutEnvironmentVariable));

    /// <inheritdoc cref="DefaultSeatContactTimeoutSeconds"/>
    private static TimeSpan SeatContactTimeout
        => ParseSeatContactTimeout(Environment.GetEnvironmentVariable(SeatContactTimeoutEnvironmentVariable));

    private async Task<int?> WaitForReadyAsync(int slot, Guid sessionId, CancellationToken ct)
    {
        var port = SlotToPort(slot);
        // Allow time for startup before the seat can answer HTTP. See DefaultSeatReadyTimeoutSeconds.
        var started = DateTimeOffset.UtcNow;
        var deadline = started + SeatReadyTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            lock (_lock)
            {
                // Process died or was released while we were waiting. NOTE: a same-name reconnect may
                // have transferred this slot to another session; only treat it as gone if the SLOT has
                // no live process — not if this specific session lost ownership (still a valid port).
                if (_disposed || !_processBySlot.TryGetValue(slot, out var proc)) return null;
                bool exited;
                int exitCode = 0;
                try { exited = proc.HasExited; if (exited) exitCode = proc.ExitCode; }
                catch { exited = true; }
                if (exited)
                {
                    CouchCoopLog.Stderr($"headless exited early slot={slot} exitCode={exitCode}");
                    RemoveNameForSlotLocked(slot);
                    ShutdownSlotLocked(slot, graceful: false);
                    RemoveSeatBindingLocked(sessionId);
                    return null;
                }
            }
            if ((await _readinessProbe(port, ct).ConfigureAwait(false)).Responding)
            {
                CouchCoopLog.Stderr($"headless ready slot={slot} port={port}");
                return port;
            }

            await Task.Delay(250, ct).ConfigureAwait(false);
        }

        // Timeout: kill the process
        CouchCoopLog.Stderr($"headless startup timeout slot={slot} port={port} — killing.");
        lock (_lock)
        {
            RemoveSeatBindingLocked(sessionId);
            RemoveNameForSlotLocked(slot);
            ShutdownSlotLocked(slot, graceful: false);
        }
        return null;
    }

    // Real readiness probe: any HTTP response (2xx/4xx/5xx) means the headless's browser server is
    // listening; only a connection-refused/timeout means it isn't up yet.
    internal static async Task<SeatListenerProbeResult> DefaultHttpReadinessAsync(int port, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(800) };
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var r = await http.GetAsync($"http://127.0.0.1:{port}/", ct).ConfigureAwait(false);
            return new SeatListenerProbeResult(true, null, SeatPortReachability.NotProbed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            // Keep the socket error and elapsed time so the readiness verdict can distinguish failure causes.
            var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var socketError = (exception as HttpRequestException)?.InnerException as System.Net.Sockets.SocketException;
            var cause = socketError is null
                ? exception.GetType().Name
                : $"{exception.GetType().Name}/{socketError.SocketErrorCode}";
            var failure = $"{cause} after {elapsed.ToString(CultureInfo.InvariantCulture)} ms";

            // On HTTP failure, one TCP connect distinguishes a reachable listener that cannot answer HTTP
            // from an unreachable port. Carry cancellation so teardown need not wait on the probe.
            var reachability = ct.IsCancellationRequested
                ? new SeatPortProbe(SeatPortReachability.NotProbed, "not probed: the attempt was cancelled")
                // The classification timeout lets a delayed refusal arrive before we report an unreachable port.
                : await SeatPortAvailability
                    .ProbeLoopbackAsync(port, SeatPortAvailability.ClassificationProbeTimeout, ct)
                    .ConfigureAwait(false);

            return new SeatListenerProbeResult(
                false, $"{failure}; {reachability.Detail}", reachability.Reachability);
        }
    }
}

/// <summary>
/// The loopback HTTP probe result, failure detail, and optional TCP reachability evidence.
/// </summary>
/// <param name="Responding">Whether any HTTP response was received.</param>
/// <param name="Failure">Exception and elapsed time on failure, or null on success.</param>
/// <param name="Reachability">TCP result after an HTTP failure, or unknown if TCP was never probed.</param>
internal readonly record struct SeatListenerProbeResult(
    bool Responding,
    string? Failure,
    SeatPortReachability Reachability);

/// <summary>
/// Real <see cref="IHeadlessProcess"/> over a spawned <see cref="Process"/>. Graceful stop sends SIGTERM
/// on Unix or signals a Windows streaming seat's event; both enter the seat's bounded exit sequence.
/// The hard <see cref="Kill"/> terminates the whole tree.
/// </summary>
internal sealed class OsHeadlessProcess(Process process, ISeatStopEvent? stopEvent = null)
    : IHeadlessProcess, IHeadlessProcessExitSignal, IDisposable
{
    private const int SIGTERM = 15;

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    public int Id => process.Id;
    public bool HasExited => process.HasExited;
    public int ExitCode => process.ExitCode;
    public Task WaitForExitAsync(CancellationToken cancellationToken)
        => process.WaitForExitAsync(cancellationToken);

    public bool RequestGracefulStop()
        => RequestGracefulStop(OperatingSystem.IsWindows(), OperatingSystem.IsLinux() || OperatingSystem.IsMacOS());

    internal bool RequestGracefulStop(bool isWindows, bool isUnix)
    {
        if (isWindows)
        {
            try { return stopEvent?.Set() ?? false; }
            catch { return false; }
        }
        // .NET's Process.Kill() always sends SIGKILL on Unix, which gives the headless no chance to
        // disconnect from ENet → the host keeps a stale peer (the phantom lobby player). Send SIGTERM
        // directly so the seat disarms capture and runs its bounded exit sequence instead.
        if (!isUnix)
        {
            return false; // non-Unix: no graceful signal available; caller falls back to Kill().
        }
        try
        {
            return kill(process.Id, SIGTERM) == 0;
        }
        catch
        {
            return false;
        }
    }

    public void KillForHostExit()
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
    }

    public void Kill()
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        // Process.Kill sends the signal asynchronously. Confirm its result before releasing the owned seat.
        process.WaitForExit(1000);
    }

    public void Dispose()
    {
        stopEvent?.Dispose();
        process.Dispose();
    }
}
