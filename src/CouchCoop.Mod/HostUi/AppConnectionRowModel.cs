using System.Globalization;
using CouchCoop.Mod.Localization;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.HostUi;

internal sealed record AppConnectionOption(SessionWebTransportMode Mode, string LabelKey, string DescriptionKey)
{
    public string Key => Mode.ToString();
}

/// <summary>The host's choice of how the native app gets its stream: the row's words, independent of the engine.</summary>
internal static class AppConnectionRowModel
{
    public const string TitleKey = "couchcoop_app_connection_title";
    public const string FixedRowKey = "couchcoop_app_connection_fixed_row";
    public const string FixedKey = "couchcoop_app_connection_fixed";

    public static IReadOnlyList<AppConnectionOption> Options { get; } =
    [
        new(SessionWebTransportMode.Shared, "couchcoop_app_connection_shared",
            "couchcoop_app_connection_shared_description"),
        new(SessionWebTransportMode.Seat, "couchcoop_app_connection_seat",
            "couchcoop_app_connection_seat_description"),
        new(SessionWebTransportMode.Off, "couchcoop_app_connection_off",
            "couchcoop_app_connection_off_description"),
    ];

    public static AppConnectionOption Selected(SessionWebTransportMode mode)
        => Options.FirstOrDefault(option => option.Mode == mode) ?? Options[0];

    public static SessionWebTransportMode? Choose(string key)
        => Options.FirstOrDefault(option => option.Key == key)?.Mode;

    /// <summary>The row's second line: the title, or that the environment variable fixes the choice.</summary>
    public static CouchCoopText RowDetail(bool fixedByVariable)
        => new(fixedByVariable ? FixedRowKey : TitleKey);

    /// <summary>
    /// What one choice does. <paramref name="seatUdpPorts"/> is the range the extra-ports choice would use, and
    /// <paramref name="fixedByVariable"/> adds why the row cannot be changed.
    /// </summary>
    public static string Description(SessionWebTransportMode mode, (int First, int Last) seatUdpPorts,
        bool fixedByVariable = false)
    {
        var option = Selected(mode);
        var description = option.Mode == SessionWebTransportMode.Seat
            ? CouchCoopText.Create(option.DescriptionKey,
                ("first", CouchCoopTextArgument.Value(seatUdpPorts.First.ToString(CultureInfo.InvariantCulture))),
                ("last", CouchCoopTextArgument.Value(seatUdpPorts.Last.ToString(CultureInfo.InvariantCulture)))).Resolve()
            : CouchCoopLocalization.Resolve(option.DescriptionKey);
        return fixedByVariable
            ? description + "\n" + CouchCoopText.Create(FixedKey,
                ("variable", CouchCoopTextArgument.Value(SessionWebTransport.EnvironmentVariable))).Resolve()
            : description;
    }
}
