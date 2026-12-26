using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Localization;
using Mode = CouchCoop.Mod.Session.SessionWebTransportMode;

// The QR dialog's native app connection row: its words, where it sits and the order a d-pad walks it. The control itself
// is a Godot node this runner cannot construct, and the engine's own focus movement is not covered here.
internal static class AppConnectionRowTests
{
    public static void Run()
    {
        ChoicesAndWords();
        TheRowSitsUnderTheRightHandCard();
        TheOpenListReadsTopToBottom();
        Console.WriteLine("AppConnectionRowTests: ok");
    }

    private static void ChoicesAndWords()
    {
        CouchCoopLocalization.SetLanguageForTests("eng");
        var options = AppConnectionRowModel.Options;
        Expect(options.Select(option => option.Mode).SequenceEqual([Mode.Shared, Mode.Seat, Mode.Off]),
            "three ordered choices");
        foreach (var option in options)
        {
            Expect(AppConnectionRowModel.Choose(option.Key) == option.Mode, "a press chooses its mode");
            Expect(AppConnectionRowModel.Selected(option.Mode) == option, "the selection follows the mode");
        }

        Expect(AppConnectionRowModel.Choose("unknown") is null && AppConnectionRowModel.Choose("1") is null,
            "an unknown selection cannot change the store");
        Expect(AppConnectionRowModel.Selected((Mode)99).Mode == Mode.Shared, "an unknown mode displays the default");

        var english = CouchCoopLocalization.CatalogFor("eng");
        Expect(english[AppConnectionRowModel.TitleKey] == "Native app connection", "the title");
        Expect(options.Select(option => english[option.LabelKey]).SequenceEqual(
            ["WebTransport", "WebTransport, extra ports", "WebSocket"]), "the labels");

        var shared = "Steadier when packets get lost, and the picture is encrypted. Uses UDP on the game's port.";
        var seat = "Steadier when packets get lost, and the picture is encrypted. Each player uses one more UDP port, "
            + "13366–13386, which the firewall must allow, for a little less work on this computer.";
        var off = "Uses a little less CPU, but stutters more when packets get lost. The app also uses it by itself when "
            + "UDP is blocked.";
        Expect(AppConnectionRowModel.Description(Mode.Shared, (13366, 13386)) == shared, "the default's description");
        Expect(AppConnectionRowModel.Description(Mode.Seat, (13366, 13386)) == seat,
            "extra ports names the range and the firewall");
        Expect(AppConnectionRowModel.Description(Mode.Off, (13366, 13386)) == off, "WebSocket's description");
        Expect(AppConnectionRowModel.Description(Mode.Off, (13366, 13386), fixedByVariable: true)
            == off + "\nCOUCHCOOP_SESSION_WEBTRANSPORT sets this, so it can't be changed here.",
            "a fixed row says which variable fixes it");
        Expect(AppConnectionRowModel.RowDetail(false).Resolve() == "Native app connection",
            "the row is titled");
        Expect(AppConnectionRowModel.RowDetail(true).Resolve() == "Set by an environment variable",
            "a fixed row says so without a hover");
        Expect(QrHoverTipCopy.TitleEntries[QrHoverTipCopy.AppConnectionTitleKey] == "Native app connection",
            "the tips are titled");
    }

    private static void TheRowSitsUnderTheRightHandCard()
    {
        Expect(AppConnectionRowLayout.Left == CouchCoopSeatModLayout.Left
            && AppConnectionRowLayout.Width == CouchCoopSeatModLayout.Width, "one column with the card above");
        Expect(AppConnectionRowLayout.Left > (1920f + CouchCoopQrDialog.PanelWidth) / 2f, "clears the centre card");
        Expect(AppConnectionRowLayout.Left + AppConnectionRowLayout.Width <= 1920f, "right edge fits");
        Expect(AppConnectionRowLayout.Top >= CouchCoopSeatModLayout.Top + CouchCoopSeatModLayout.Height,
            "clears the card above, so nothing there moves");
        Expect(AppConnectionRowLayout.Top + AppConnectionRowLayout.Height <= 1080f, "bottom edge fits");

        var listTop = AppConnectionRowLayout.Top + CouchCoopQrHostSelect.ListTop(3, opensUpward: true);
        Expect(listTop + 3 * CouchCoopQrHostSelect.RowHeight == AppConnectionRowLayout.Top,
            "the open list ends where the closed row starts");
        Expect(listTop >= CouchCoopSeatModLayout.Top + CouchCoopSeatModLayout.ListTop + CouchCoopSeatModLayout.ListHeight,
            "the open list leaves the seat mod rows uncovered");
        Expect(listTop >= CouchCoopSeatModLayout.Top + CouchCoopCouchPlayPanel.DescriptionTop
            + CouchCoopCouchPlayPanel.DescriptionHeight, "and the couch play card's description");
        Expect(CouchCoopQrHostSelect.ListTop(3, opensUpward: false) == CouchCoopQrHostSelect.RowHeight,
            "the other pickers still open downward");
    }

    private static void TheOpenListReadsTopToBottom()
    {
        var rows = new[] { "shared", "seat", "off" };
        Expect(CouchCoopQrHostSelect.FocusOrder("current", [], opensUpward: true).SequenceEqual(["current"]),
            "the closed row is one stop");
        Expect(CouchCoopQrHostSelect.FocusOrder("current", rows, opensUpward: true)
            .SequenceEqual(["shared", "seat", "off", "current"]), "up from the row walks into the list above it");
        Expect(CouchCoopQrHostSelect.FocusOrder("current", rows, opensUpward: false)
            .SequenceEqual(["current", "shared", "seat", "off"]), "a downward list keeps its order");

        // With close after it, as the dialog declares them: down from the row reaches close, up reaches the list.
        var links = CouchCoopModalFocusChain.Neighbors(index: 3, count: 5);
        Expect(links is { Previous: 2, Next: 4 }, "the closed row links to the nearest option and to close");
    }

    private static void Expect(bool condition, string because)
    {
        if (!condition) throw new InvalidOperationException($"AppConnectionRowTests failed: {because}");
    }
}
