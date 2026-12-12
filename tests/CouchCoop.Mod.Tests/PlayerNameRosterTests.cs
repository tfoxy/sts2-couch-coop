using System.Text.Json;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Contracts;

internal static class PlayerNameRosterTests
{
    public static void Run()
    {
        RosterNamesCarriesTheHostAndRemotePlayers();
        RosterNamesSkipsPlaceholderAndUnnamedPlayers();

        JoiningSeatAndClaimsOutrankThePublishedRoster();
        PublishedRosterNamesNonSeatNetIds();
        ExistingFileEntriesSurviveARewrite();

        SyncAppliesOnlyNewAndChangedNames();
        SyncRetriesFailedActionsWhenPushedAgain();
        InvalidRosterDoesNotChangeAppliedState();
        MissingCapabilityIsReportedOnce();
        SyncCoalescesWhileAnApplyIsBlocked();
        Console.WriteLine("PlayerNameRosterTests: ok (10 cases)");
    }

    // ---- CouchCoopLobbyParticipation.RosterNames -------------------------------------------------------------

    // The whole point of publishing: a seat cannot resolve the HOST (whose netId is its SteamID64 on a Steam-
    // hosted session) or a genuine remote Steam friend on its own. Both must travel in the roster.
    private static void RosterNamesCarriesTheHostAndRemotePlayers()
    {
        const ulong steamHost = 76561198000000123UL;
        const ulong steamFriend = 76561198000000999UL;
        var names = CouchCoopLobbyParticipation.RosterNames(Lobby(
            LobbyPlayer($"p:{steamHost}", "Plapla"),
            LobbyPlayer($"p:{steamFriend}", "Remote Friend"),
            LobbyPlayer("p:1002", "pla1")))!;

        Assert(names.Count == 3, "every named lobby player is published");
        Assert(names.Any(entry => entry.NetId == steamHost && entry.Name == "Plapla"),
            "the Steam-hosted host's own SteamID64 → persona name is published (the seats cannot resolve it)");
        Assert(names.Any(entry => entry.NetId == steamFriend && entry.Name == "Remote Friend"),
            "a genuine remote Steam player is published too");
        Assert(names.Any(entry => entry.NetId == 1002UL && entry.Name == "pla1"), "couch seats are published");

        var runNames = CouchCoopLobbyParticipation.RosterNames(Run(
            RunPlayer($"p:{steamHost}", "Plapla", isHost: true),
            RunPlayer("p:1002", "pla1", isHost: false)))!;
        Assert(runNames.Count == 2 && runNames.Any(entry => entry.NetId == steamHost),
            "a live run publishes its players the same way (the lobby is gone by then)");
    }

    private static void RosterNamesSkipsPlaceholderAndUnnamedPlayers()
    {
        var names = CouchCoopLobbyParticipation.RosterNames(Lobby(
            LobbyPlayer("p:1002", null),
            LobbyPlayer("p:1003", "   "),
            // Both platform strategies fall back to playerId.ToString() when they cannot name someone, so a
            // "name" that IS the netId means UNKNOWN — publishing it would bake the placeholder into the durable
            // roster and then beat the real name once it resolved.
            LobbyPlayer("p:1004", "1004"),
            LobbyPlayer("not-a-player-id", "Nope"),
            LobbyPlayer("p:1005", "pla3")))!;

        Assert(names.Count == 1 && names[0].NetId == 1005UL && names[0].Name == "pla3",
            "unnamed, blank, netId-placeholder and unparseable players are all skipped");
    }

    // ---- HeadlessClientManager.BuildMultiplayerNameEntries ---------------------------------------------------

    // Authority order: the seat being bound right now, then live name claims, then the host's published roster.
    // A claim is the name that player typed for this seat; the published roster is the host's resolution of the
    // same seat and may lag it by a state tick, so it must never overwrite one.
    private static void JoiningSeatAndClaimsOutrankThePublishedRoster()
    {
        var entries = HeadlessClientManager.BuildMultiplayerNameEntries(
            joiningNetId: 1003UL,
            joiningName: "pla2",
            claimedSlotNames: [(1002UL, "pla1")],
            publishedNames: new Dictionary<ulong, string> { [1002] = "stale-pla1", [1003] = "stale-pla2" },
            existingEntries: new Dictionary<ulong, string>());

        Assert(NameFor(entries, 1003) == "pla2", "the joining seat's name wins over a lagging published entry");
        Assert(NameFor(entries, 1002) == "pla1", "a live name claim wins over a lagging published entry");
        Assert(entries.Count == 2, "…and neither is duplicated");
    }

    private static void PublishedRosterNamesNonSeatNetIds()
    {
        const ulong steamHost = 76561198000000123UL;
        var entries = HeadlessClientManager.BuildMultiplayerNameEntries(
            joiningNetId: 1002UL,
            joiningName: "pla1",
            claimedSlotNames: [],
            publishedNames: new Dictionary<ulong, string> { [steamHost] = "Plapla" },
            existingEntries: new Dictionary<ulong, string>());

        Assert(NameFor(entries, steamHost) == "Plapla",
            "the host's SteamID64 is written into the roster the seat reads at construction — without it the "
            + "seat prints 17 digits where the host's name belongs");
        Assert(NameFor(entries, 1002) == "pla1", "…alongside the joining seat");
    }

    private static void ExistingFileEntriesSurviveARewrite()
    {
        var entries = HeadlessClientManager.BuildMultiplayerNameEntries(
            joiningNetId: 1002UL,
            joiningName: "pla1",
            claimedSlotNames: [],
            publishedNames: new Dictionary<ulong, string>(),
            existingEntries: new Dictionary<ulong, string> { [1002] = "someone-else", [1004] = "Bob" });

        Assert(NameFor(entries, 1004) == "Bob",
            "a netId this session knows nothing about keeps its remembered name: the file is the ONLY persistent "
            + "netId→name map, and it is what relabels the seats of a reloaded saved run");
        Assert(NameFor(entries, 1002) == "pla1", "…but the live joiner overrides the remembered name for its seat");
    }

    // ---- HeadlessClientNameSync ------------------------------------------------------------------------------

    private static void SyncAppliesOnlyNewAndChangedNames()
    {
        var applied = new List<(ulong, string)>();
        var sync = new HeadlessClientNameSync(true, (id, name) => { applied.Add((id, name)); return true; });
        var first = Roster((1002, "pla1"), (76561198000000123, "Plapla"));
        Wait(sync.Accept(first));
        Assert(applied.SequenceEqual([(1002UL, "pla1"), (76561198000000123UL, "Plapla")]),
            "the initial push applies the whole roster, including the host");
        Assert(sync.AppliedHash == SeatNamesRoster.HashBody(first), "the applied hash matches the accepted roster");
        applied.Clear();

        var next = Roster((1002, "pla1"), (76561198000000123, "Host"), (1003, "pla2"));
        Wait(sync.Accept(next));
        Wait(sync.Accept(next));
        Assert(applied.SequenceEqual([(76561198000000123UL, "Host"), (1003UL, "pla2")]),
            "an update applies each new or renamed player once");
    }

    private static void SyncRetriesFailedActionsWhenPushedAgain()
    {
        var attempts = new List<ulong>();
        var canApplySecond = false;
        var sync = new HeadlessClientNameSync(true, (id, _) =>
        {
            attempts.Add(id);
            return id != 1003 || canApplySecond;
        });
        var first = Roster((1002, "pla1"));
        Wait(sync.Accept(first));
        var next = Roster((1002, "pla1"), (1003, "pla2"), (1004, "pla3"));
        Wait(sync.Accept(next));
        Assert(sync.AppliedHash == SeatNamesRoster.HashBody(first), "a partly applied roster leaves the hash stale");
        canApplySecond = true;
        Wait(sync.Accept(next));

        Assert(attempts.SequenceEqual([1002UL, 1003UL, 1004UL, 1003UL]), "only the failed action is retried");
        Assert(sync.AppliedHash == SeatNamesRoster.HashBody(next), "a successful retry advances the hash");
    }

    private static void InvalidRosterDoesNotChangeAppliedState()
    {
        var calls = 0;
        var sync = new HeadlessClientNameSync(true, (_, _) => { calls++; return true; });
        var first = Roster((1002, "pla1"));
        Wait(sync.Accept(first));

        Assert(sync.Accept("["u8.ToArray()) is null, "malformed JSON is refused");
        Assert(sync.Accept("[{\"net_id\":1003,\"name\":\"pla2\"},{\"net_id\":1004}]"u8.ToArray()) is null,
            "an invalid entry causes the entire roster to be refused");
        Assert(calls == 1 && sync.AppliedHash == SeatNamesRoster.HashBody(first),
            "the rejected payloads never change the applied roster");
    }

    private static void MissingCapabilityIsReportedOnce()
    {
        var logs = new List<string>();
        var sync = new HeadlessClientNameSync(false, (_, _) => throw new InvalidOperationException("unexpected apply"),
            logs.Add);
        Assert(sync.Accept(Roster((1002, "pla1"))) is null && sync.Accept(Roster((1003, "pla2"))) is null,
            "names stay unavailable for the life of the seat");
        Assert(sync.NamesUnavailable && sync.AppliedHash is null, "the status can report names unavailable");
        Assert(logs.Count == 1 && logs[0].Contains("showing player IDs"), "the degradation is logged once");
    }

    private static void SyncCoalescesWhileAnApplyIsBlocked()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var applied = new List<string>();
        var sync = new HeadlessClientNameSync(true, (_, name) =>
        {
            applied.Add(name);
            if (name == "first")
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            }
            return true;
        });

        var worker = sync.Accept(Roster((1002, "first")));
        try
        {
            Assert(entered.Wait(TimeSpan.FromSeconds(5)), "apply starts off the request thread");
            Assert(sync.Accept(Roster((1002, "second"))) == worker, "the latest roster is queued behind the active one");
            Assert(sync.Accept(Roster((1002, "latest"))) == worker, "the queued roster is replaced");
        }
        finally { release.Set(); }
        Wait(worker);
        Assert(applied.SequenceEqual(["first", "latest"]), "applies are serial and the queued roster is latest-wins");
    }

    private static byte[] Roster(params (ulong NetId, string Name)[] entries)
        => JsonSerializer.SerializeToUtf8Bytes(entries.Select(entry => new { net_id = entry.NetId, name = entry.Name }));

    private static void Wait(Task? work)
        => (work ?? throw new InvalidOperationException("roster was refused")).WaitAsync(TimeSpan.FromSeconds(5))
            .GetAwaiter().GetResult();

    // ---- helpers ---------------------------------------------------------------------------------------------

    private static string? NameFor(IEnumerable<HeadlessClientManager.MultiplayerNameEntry> entries, ulong netId)
        => entries.FirstOrDefault(entry => entry.net_id == netId)?.name;

    internal static RosterLobbySeat LobbyPlayer(string id, string? name)
        => new(id, name, "ironclad", IsConnected: false);

    internal static RosterFacts Lobby(params RosterLobbySeat[] players)
        => new(RosterRootScenes.CharacterSelect,
            new RosterLobby("host", "p:1", false, players, []), null);

    internal static RosterRunSeat RunPlayer(string id, string name, bool isHost)
        => new(id, name, "ironclad", isHost, IsConnected: true);

    internal static RosterFacts Run(params RosterRunSeat[] players)
        => new(RosterRootScenes.Run, null, new RosterRun("multiplayer", "p:1", players));

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("PlayerNameRosterTests: " + message);
        }
    }
}
