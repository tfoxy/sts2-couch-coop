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
    /// <see cref="SeatReadyTimeoutEnvironmentVariable"/> resolved to a timeout: unset / blank / unparseable ⇒
    /// <see cref="DefaultSeatReadyTimeoutSeconds"/>; anything else ⇒ that many seconds, clamped into
    /// <see cref="MinSeatReadyTimeoutSeconds"/>..<see cref="MaxSeatReadyTimeoutSeconds"/>. Anything that does not
    /// parse as a plain number of seconds — <c>"sixty"</c>, but also <c>"60s"</c> — falls back to the default
    /// rather than being guessed at: honouring half of a malformed value would silently give the operator a
    /// deadline they did not ask for. Pure, so the band is testable without a game install.
    /// </summary>
    internal static TimeSpan ParseSeatReadyTimeout(string? raw)
        => ParseSeatTimeout(raw, DefaultSeatReadyTimeoutSeconds);

    /// <summary>
    /// <see cref="SeatContactTimeoutEnvironmentVariable"/> resolved to a timeout, on exactly the terms above:
    /// unset / blank / unparseable ⇒ <see cref="DefaultSeatContactTimeoutSeconds"/>, anything else clamped into
    /// the same band. One rule for both deadlines, so an operator who has learned one has learned the other.
    /// </summary>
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


    // Read per wait rather than cached: it costs one environment lookup per join, and a cached copy would be one
    // more thing to reason about on the hot-reload path for no gain.
    private static TimeSpan SeatReadyTimeout
        => ParseSeatReadyTimeout(Environment.GetEnvironmentVariable(SeatReadyTimeoutEnvironmentVariable));

    /// <inheritdoc cref="DefaultSeatContactTimeoutSeconds"/>
    private static TimeSpan SeatContactTimeout
        => ParseSeatContactTimeout(Environment.GetEnvironmentVariable(SeatContactTimeoutEnvironmentVariable));

    private async Task<int?> WaitForReadyAsync(int slot, Guid sessionId, CancellationToken ct)
    {
        var port = SlotToPort(slot);
        // The headless ENet-joins, preloads ~770 'Common' assets, builds the lobby scene, and only THEN starts its
        // browser HTTP server. Cold starts (first launch into a freshly isolated user dir, dummy-renderer texture
        // churn) routinely take 20-30s, and a low-power host (a Steam Deck's 15W, shared with the GPU, while it is
        // also running the host game) can run well past that while starting perfectly normally — so the deadline is
        // set against what the phone will wait for, not against a desktop stopwatch. See
        // DefaultSeatReadyTimeoutSeconds for the number, and SeatReadyTimeoutEnvironmentVariable to override it.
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
                    _sessionToSlot.Remove(sessionId);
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
            _sessionToSlot.Remove(sessionId);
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
            // WHY it failed, not only that it did. "Not responding" on its own fitted three unrelated causes
            // (see SeatReadinessVerdict), and the difference between a REFUSED connection (nothing is listening
            // yet) and a DROPPED one (a local firewall rule ate the host's own loopback packet) is exactly the
            // evidence that tells two of them apart.
            var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var socketError = (exception as HttpRequestException)?.InnerException as System.Net.Sockets.SocketException;
            var cause = socketError is null
                ? exception.GetType().Name
                : $"{exception.GetType().Name}/{socketError.SocketErrorCode}";
            var failure = $"{cause} after {elapsed.ToString(CultureInfo.InvariantCulture)} ms";

            // …and then ONE raw TCP connect, on the failure path only, because the HTTP timeout alone still
            // fits two very different states. A DROPPED packet never completes the handshake. A listener that is
            // BOUND BUT WEDGED — accept loop stuck, HTTP server mid-init — completes it from the kernel backlog
            // and only the read times out. Both print the same TaskCanceledException, so without this the second
            // one would be reported as a firewall problem on a machine whose firewall is fine. A healthy join
            // never reaches here, and the connect carries the caller's token so a shutdown is not delayed.
            var reachability = ct.IsCancellationRequested
                ? new SeatPortProbe(SeatPortReachability.NotProbed, "not probed: the attempt was cancelled")
                // ClassificationProbeTimeout, NOT the survey's 250 ms: telling a refusal from a dropped packet
                // is the entire job here, and on Windows a refusal takes ~2 s to arrive (see that
                // constant). Under the shorter budget every Windows "nothing is listening" read as a dropped
                // packet and was reported to the operator as their firewall.
                : await SeatPortAvailability
                    .ProbeLoopbackAsync(port, SeatPortAvailability.ClassificationProbeTimeout, ct)
                    .ConfigureAwait(false);

            return new SeatListenerProbeResult(
                false, $"{failure}; {reachability.Detail}", reachability.Reachability);
        }
    }
}

/// <summary>
/// One result of the host's own loopback HTTP probe of a seat's assigned browser port, WITH the reason it
/// failed. The reason is the point: the probe used to return a bare bool, and the single word "not responding"
/// that produced was the whole evidence behind a message that fitted a port conflict, a local firewall rule and
/// a blocked phone equally well.
/// </summary>
/// <param name="Responding">Whether anything answered HTTP on the port. Any status code counts.</param>
/// <param name="Failure">Exception type (and socket error, where there is one) plus elapsed ms; null on success.</param>
/// <param name="Reachability">
/// What a raw TCP connect found immediately afterwards — measured only when the HTTP probe failed, and the fact
/// that separates "this machine is dropping its own packets" from "the listener is there and not serving yet".
/// <see cref="SeatPortReachability.NotProbed"/> whenever it was not measured, which must never be read as either.
/// </param>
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
