namespace CouchCoop.Mod.Connections;

/// <summary>
/// A device that found this PC and then could not connect, as the shared host library lists it. The panel shows
/// one row for each (<see cref="ConnectionRegistry.SetDeviceTrouble(IReadOnlyList{DeviceTrouble})"/>).
/// </summary>
/// <param name="Refused">The device's connection was refused; otherwise it timed out.</param>
public sealed record DeviceTrouble(string Address, bool Refused)
{
    /// <summary>
    /// <c>CouchCoopConnectionPanel.IssueKey</c> MUST carry an arm for both codes: an unmapped code shows the
    /// <c>join</c> sentence.
    /// </summary>
    public const string TimeoutCode = "device-connect-timeout";

    public const string RefusedCode = "device-connect-refused";

    public string Code => Refused ? RefusedCode : TimeoutCode;

    /// <summary>English, for the copyable report. The PANEL resolves its own localized strings.</summary>
    public string Summary => Refused
        ? $"{Prefix(Address)} The game is not accepting connections on that port."
        : FirewallSummary(Address, false);

    private static string Prefix(string address) => $"A device at {address} found this PC but could not connect.";

    internal static string FirewallSummary(string address, bool blocks) => Prefix(address) + (blocks
        ? " This PC's firewall is blocking it."
        : " This PC's firewall may be blocking it.");

    internal const string FirewallAction = "Allow Slay the Spire 2 through this PC's firewall, then try again on the device.";

    public string Action => Refused
        ? "Close multiplayer hosting, open it again, then try again on the device."
        : FirewallAction;
}
