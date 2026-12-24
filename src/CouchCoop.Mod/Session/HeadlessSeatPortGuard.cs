using System.Globalization;
using System.Net;
using System.Net.Sockets;
using CouchCoop.Mod.Connections;

namespace CouchCoop.Mod.Session;

/// <summary>
/// Refuses to run a seat that could not bind the browser port its host assigned it, and says so through the
/// host's own connection-control channel before the process goes away.
/// </summary>
/// <remarks>
/// <para>
/// A host treats its preferred port as a preference: when it is taken, the host walks upward to the next free
/// port and publishes the one it bound (see <see cref="Server.BrowserPortFile"/>).
/// </para>
/// <para>
/// A direct seat must bind the assigned port because the host probes that port and sends the browser
/// there. The seat reports its bound port over the authenticated heartbeat as
/// <c>HeadlessConnectionStatus.BrowserPort</c>.
/// </para>
/// <para>
/// The shape is <see cref="HeadlessSeatBuildGuard"/>'s: report a terminal status through the authenticated
/// control channel so the host can name the cause to the player, then exit hard rather than run on in a state
/// the host cannot address. The two guards differ only in when they can fire — a build mismatch is knowable at
/// mod init, an unavailable port only once the listener is actually brought up.
/// </para>
/// </remarks>
internal static class HeadlessSeatPortGuard
{
    /// <summary>
    /// The native-status error code a seat that could not bind its assigned port reports. The host maps it to
    /// its own connection issue code (<c>HeadlessClientManager.SeatPortTakenCode</c>'s panel copy) rather than
    /// letting it land in the generic native-rejection bucket.
    /// </summary>
    internal const string UnavailableErrorCode = "couchcoop-seat-port-unavailable";

    /// <summary>How long the seat waits for its one-shot report to reach the host before exiting.</summary>
    private static readonly TimeSpan ReportDeadline = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Whether this process must bind <paramref name="preferredPort"/> exactly. True only for a seat: a host
    /// keeps its walk (see the remarks). Pure, so the polarity is testable without a game process.
    /// </summary>
    internal static bool MustBindExactly(bool isSeat, int preferredPort) => isSeat && preferredPort > 0;

    /// <summary>
    /// Bring up the browser listener: a host walks upward from <paramref name="preferredPort"/>, a seat binds
    /// exactly that port or throws <see cref="SeatPortUnavailableException"/>.
    /// </summary>
    internal static TcpListener Bind(
        IPAddress bindAddress,
        int preferredPort,
        bool isSeat,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        var exact = MustBindExactly(isSeat, preferredPort);
        for (var port = preferredPort; port <= ushort.MaxValue; port++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var listener = Server.BrowserTcpListener.Create(bindAddress, port);
            try
            {
                listener.Start();
                return listener;
            }
            catch (SocketException exception)
            {
                listener.Stop();
                if (exact) throw new SeatPortUnavailableException(preferredPort, bindAddress, exception);
            }
        }

        throw new InvalidOperationException($"No local port was available at or above {preferredPort}.");
    }

    /// <summary>
    /// The report detail for a seat that could not bind its assigned port. Pure, so the wording is testable
    /// without a socket. English on purpose: it is quoted verbatim into the copyable report and onto the phone.
    /// </summary>
    internal static string Detail(int preferredPort, IPAddress bindAddress, string socketError)
        => $"This player's game was assigned browser port {preferredPort.ToString(CultureInfo.InvariantCulture)} "
            + $"and could not bind it on {bindAddress} ({socketError}). Another program on this computer owns that "
            + "port. The seat did not move to a different port, because the host and the browser both address it "
            + "by the assigned one.";

    /// <summary>
    /// Report <paramref name="failure"/> to the host and terminate this process. Never returns normally.
    /// </summary>
    public static void ReportAndExit(SeatPortUnavailableException failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        var detail = Detail(failure.PreferredPort, failure.BindAddress, failure.SocketError);
        CouchCoopLog.Error($"seat refused: assigned browser port unavailable. {detail}");
        CouchCoopLog.Stderr($"seat refused: assigned browser port unavailable. {detail}");

        try
        {
            using var deadline = new CancellationTokenSource(ReportDeadline);
            HeadlessConnectionReporter
                .ReportTerminalFailureAsync(UnavailableErrorCode, detail, deadline.Token)
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception exception)
        {
            // The host still learns something: the process is about to exit, which it reports as a closed
            // client game. Losing the precise cause is better than serving a port nobody will ask for.
            CouchCoopLog.Stderr(
                $"seat port report failed: {exception.GetType().Name}: {exception.Message}");
        }

        // Not a polite quit: there is no browser attached to drain, and the one outcome that must be impossible
        // is this process going on to serve a port the host never hands out.
        HeadlessForceExit.Now();
    }
}

/// <summary>A seat could not bind the browser port its host assigned it, and may not move to another.</summary>
internal sealed class SeatPortUnavailableException(int preferredPort, IPAddress bindAddress, SocketException cause)
    : Exception(
        $"The assigned browser port {preferredPort.ToString(CultureInfo.InvariantCulture)} could not be bound on "
            + $"{bindAddress} ({cause.SocketErrorCode}).",
        cause)
{
    public int PreferredPort { get; } = preferredPort;
    public IPAddress BindAddress { get; } = bindAddress;
    public string SocketError { get; } = cause.SocketErrorCode.ToString();
}
