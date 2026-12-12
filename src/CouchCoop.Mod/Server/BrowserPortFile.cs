using System.Globalization;

namespace CouchCoop.Mod.Server;

/// <summary>
/// The host's bound browser port, written into its Godot user dir so external tools can find it.
/// </summary>
/// <remarks>
/// <para>
/// WHY IT EXISTS. <c>COUCHCOOP_PREFERRED_PORT</c> is a PREFERENCE, not an assignment:
/// <see cref="CouchCoopBrowserServer.StartAsync"/> walks upward when the preferred port is taken, so a launcher
/// that assumes its request was honoured can end up talking to a completely different process — or, more often,
/// waiting forever on a port nothing ever binds. The same reasoning already produced
/// <see cref="SecureOriginEndpoint"/>, but that one is published over HTTP and so is only reachable by someone who
/// already knows the port; this is the bootstrap case, where the port is exactly what is missing.
/// </para>
/// <para>
/// WHY A FILE AND NOT A LOG LINE. The port has to be readable by a QA script that did not capture the game's
/// stdout (a detached launch nulls it), that may attach to an instance somebody else started, and that must be
/// able to tell "not up yet" from "up on a port I did not expect". A file in the instance's own user dir is
/// addressable from the instance NAME alone, which is the only handle such a script reliably has.
/// </para>
/// <para>
/// IT CARRIES THE PID, and that is not decoration. The file is removed on a clean stop, but <c>sts2 game close</c>
/// KILLS the process — verified — so a stale entry outliving its listener is the normal case, not the edge one.
/// A stale port is worse than no port: another process can bind it, and a reader that trusted the file would then
/// drive somebody else's game. The writer's own pid makes the record self-invalidating, and
/// <c>scripts/lib/instance-port.mjs</c> refuses a file whose process is gone.
/// </para>
/// </remarks>
public static class BrowserPortFile
{
    /// <summary>The file name, inside <c>user://couch-coop/</c>. Read by <c>scripts/lib/instance-port.mjs</c>.</summary>
    public const string FileName = "browser-port";

    /// <summary>
    /// The env var a spawned seat carries its slot number in (see
    /// <c>HeadlessClientManager.SeatLaunchEnvironment</c>). Present only in a seat process.
    /// </summary>
    private const string SlotEnvironmentVariable = "COUCHCOOP_HEADLESS_SLOT";

    // A seat can share the host's user directory, so it must leave the host's record alone.
    private static bool IsSeat()
        => int.TryParse(Environment.GetEnvironmentVariable(SlotEnvironmentVariable)?.Trim(),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var slot) && slot > 0;

    /// <summary>Write the host's bound HTTP port when the user dir can be resolved.</summary>
    public static void Publish(int port) => Publish(port, TryResolvePath());

    internal static void Publish(int port, string? path)
    {
        if (IsSeat() || path is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // One line of JSON, written whole (never appended) so a reader cannot catch a half-updated value.
            File.WriteAllText(
                path,
                "{\"port\":"
                    + port.ToString(CultureInfo.InvariantCulture)
                    + ",\"pid\":"
                    + Environment.ProcessId.ToString(CultureInfo.InvariantCulture)
                    + "}\n");
        }
        catch (IOException)
        {
            // A read-only or racing user dir is not a reason to fail a launch.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Remove the host's record on a clean stop so readers do not trust a stale port.</summary>
    public static void Clear() => Clear(TryResolvePath());

    internal static void Clear(string? path)
    {
        if (IsSeat() || path is null)
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// The record path under the current Godot user directory.
    /// </summary>
    private static string? TryResolvePath()
        => CouchCoopUserFile.TryResolve(FileName);
}
