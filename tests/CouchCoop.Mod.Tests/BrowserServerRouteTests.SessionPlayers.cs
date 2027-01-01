using System.Net;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Tests;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    private static JsonElement PlayerRow(JsonElement list, string name)
        => list.GetProperty("players").EnumerateArray().Single(row => row.GetProperty("name").GetString() == name);

    private static async Task<JsonElement> ChangedPlayersAsync(CouchCoopBrowserServer server, Action signal,
        CancellationToken token)
    {
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Done() => published.TrySetResult();
        server.PlayersPublished += Done;
        try
        {
            signal();
            await published.Task.WaitAsync(token);
            return JsonSerializer.Deserialize<JsonElement>(
                await SessionArtifactAsync(server, SessionPlayers.Path, false, token));
        }
        finally { server.PlayersPublished -= Done; }
    }

    internal static async Task RunSessionPlayersAsync()
    {
        var checks = 0;
        void Check(bool ok, string label) { Expect(ok, label); checks++; }
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = stop.Token;
        var launches = 0;
        using var manager = new HeadlessClientManager(slot =>
        {
            launches++;
            return new HeadlessConnectionLifecycleTests.FakeProcess(40000 + slot);
        }, (_, _) => Task.FromResult(true), sharedRelay: true, registerProcessExit: false, maxSeatsProbe: () => 63);
        var host = new RosterLobbySeat("p:1", "Host", null, true);
        var alex = new RosterLobbySeat("p:1002", "Alex", "silent", true);
        var lobby = PlayerNameRosterTests.Lobby(host, new("p:94000", "Remote", "other", true), alex);
        RosterFacts? roster = lobby;
        var cap = 4;
        var facts = new CouchCoopGameFactsTests.FakeFacts { RosterRead = () => roster, CapRead = () => cap };
        var prior = GameMainThread.Source;
        using var main = new HopCountingMainThread();
        GameMainThread.Source = main;
        using var access = new TestHostBrowserAccess();
        var clock = new HeadlessClientManagerTests.ReconnectClock();
        var origin = Environment.GetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable);
        try
        {
            Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, "https://client.example");
            await CouchCoopGameFactsTests.WithSourceAsync(facts, Run);
            Check(clock.ActiveCount == 0 && access.ListenerCount == 0, "stopping the server releases picker signals");
            await SparseProfileChoicesAsync(token, Check);
            await SavedSeatAsync(token, Check, stalePick: true, minor1: false);
            await SavedSeatAsync(token, Check, stalePick: false, minor1: false);
            await SavedSeatAsync(token, Check, stalePick: false, minor1: true);
            await SessionPlayerReturnsAsync(token, Check, byId: true);
            await SessionPlayerReturnsAsync(token, Check, byId: false);
            await SessionSeatsAsync(token, profile: true, minor1: true, sharedReturns: true);
            await SessionSeatsAsync(token, profile: true, minor1: true, sharedReturns: true, promoteClaim: true);
            await SessionSeatsAsync(token, profile: true, minor1: true, sharedReturns: true, promoteClaim: true, reserveMovedSeat: true);
            await PresentationReservationAsync(token, Check);
        }
        finally
        {
            GameMainThread.Source = prior;
            Environment.SetEnvironmentVariable(CouchCoopWebOrigin.ClientOriginVariable, origin);
        }
        Console.WriteLine($"Session players: {checks} assertions");

        async Task Run()
        {
            using var root = new TempStaticRoot();
            var assets = new CapturingAssetAdapter();
            var runtime = new RecordingSpirectlRuntime();
            // Use the generation entry point without StartAsync, as on the installed host.
            await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path), assets,
                runtime.NewEnvelopeFactory(), headlessManager: manager, isHeadlessClient: false,
                hostBrowserAccess: access, rendererSwapHost: new SessionHost()) { PickerClock = clock };
            const string offer = "/client/session/offer.json";
            const string list = "/client/session/players.json";
            const string icon = "/client/session/icon/silent.png";
            async Task<JsonElement> Read(string path = list)
                => JsonSerializer.Deserialize<JsonElement>(await SessionArtifactAsync(server, path, false, token));
            Task<JsonElement> Change(Action signal) => ChangedPlayersAsync(server, signal, token);
            Task<JsonElement> Push(RosterFacts? next)
            {
                roster = next;
                return Change(CouchCoopRosterSignals.NoteNameChanged);
            }
            async Task<string> Request(string path, string origin, string peer)
            {
                var request = $"GET {path} HTTP/1.1\r\nHost: 192.168.1.5:13337\r\nOrigin: {origin}\r\n\r\n";
                using var stream = new MemoryStream();
                stream.Write(Encoding.ASCII.GetBytes(request));
                stream.Position = 0;
                await server.ServeAsync(stream, false, IPAddress.Parse(peer), token);
                return Encoding.Latin1.GetString(stream.ToArray().AsSpan(request.Length));
            }

            Check(!(await Read(offer)).TryGetProperty("players", out _) && clock.ActiveCount == 0 && access.ListenerCount == 0,
                "no minor leaves the observer asleep and the offer unchanged");
            Check((await Read(offer + "?minor=1")).GetProperty("players").GetBoolean(), "minor offers selection");
            var reads = (facts.RosterReads, facts.CapReads, main.Hops);
            var initial = await Read();
            var alexRow = PlayerRow(initial, "Alex");
            var id = alexRow.GetProperty("id").GetString();
            Check(initial.GetProperty("players").GetArrayLength() == 2 && PlayerRow(initial, "Host").GetProperty("host").GetBoolean()
                && id != "p:1002" && alexRow.GetProperty("joinable").GetBoolean() && initial.GetProperty("nameEntry").GetBoolean(),
                "new lobby shows the host and Alex, excludes remote and permits a name");
            Check(alexRow.GetProperty("icon").GetString() == icon && assets.LastKey == "model://characters/silent/icon"
                && (await SessionArtifactAsync(server, icon, true, token)).SequenceEqual(new byte[] { 1, 2, 3 }),
                "character icon shares the model source");
            foreach (var path in new[] { "/client/session/icon/other.png", "/client/session/icon/silent.webp",
                "/client/session/icon/..%2fsilent.png" })
                Check((await SessionResponseAsync(server, path, false, token)).Status == 404, $"unlisted {path}");
            foreach (var path in new[] { list, icon })
            {
                var allowed = await Request(path, "https://client.example", "10.0.0.2");
                Check(allowed.StartsWith("HTTP/1.1 200") && allowed.Contains("Access-Control-Allow-Origin: https://client.example")
                    && allowed.Contains("Cache-Control: no-store"), "the configured shell can read " + path);
                Check((await Request(path, "null", "10.0.0.2")).StartsWith("HTTP/1.1 403"), "opaque origin refused");
                Check((await Request(path, "https://client.example", "203.0.113.4")).StartsWith("HTTP/1.1 403"),
                    "public HTTP peer refused");
            }
            Check((await Read()).GetRawText() == initial.GetRawText() && reads == (facts.RosterReads, facts.CapReads, main.Hops)
                && launches == 0 && !manager.HasNameClaim("Alex") && !access.Started, "GETs read only the published revision");
            Check((await Push(lobby)).GetRawText() == initial.GetRawText(), "no content change keeps revision");
            Check(clock.Timers.First().Disposed, "a later read replaced the original timer");
            clock.Timers.First().FireQueuedCallback();
            Check(clock.ActiveCount == 1 && access.ListenerCount == 1,
                "a queued expiry cannot close a renewed picker");
            Check((await Push(lobby)).GetRawText() == initial.GetRawText(), "the renewed observer still publishes");
            clock.Advance(ZeroClientGuard.ReleaseGrace);
            Check(clock.ActiveCount == 0 && access.ListenerCount == 0,
                "the idle picker releases roster and access subscriptions");
            cap = 3;
            CouchCoopRosterSignals.NoteNameChanged();
            var full = await Read();
            Check(!full.GetProperty("nameEntry").GetBoolean()
                && PlayerRow(full, "Alex").GetProperty("id").GetString() == id
                && full.GetProperty("revision").GetUInt32() == initial.GetProperty("revision").GetUInt32() + 1,
                "a list after idle gets a fresh baseline without another offer");
            var blocked = await Change(() => access.Set(false));
            var blockedHost = PlayerRow(blocked, "Host");
            Check(!blockedHost.GetProperty("joinable").GetBoolean() && blockedHost.GetProperty("reason").GetString()!.Length > 0
                && PlayerRow(blocked, "Alex").GetProperty("joinable").GetBoolean(), "host access disables just the host");
            await Change(() => access.Set(true));

            var unordered = PlayerNameRosterTests.Lobby(host, new("p:1003", "Zed", null, true), alex);
            var picker = BrowserAssignmentClassifier.Classify(unordered, new BrowserSessionRegistry(), null);
            var listed = (await Push(unordered)).GetProperty("players").EnumerateArray()
                .Select(row => row.GetProperty("name").GetString()).ToArray();
            Check(listed.SequenceEqual(picker.Players.Select(player => player.Name)),
                $"expected picker order Alex, Host, Zed, got {string.Join(", ", listed)}");
            await Push(lobby);

            var page = await ConnectSessionAsync(server, token, origin: null, path: "/ws?" + GatedQuery);
            using (page.Socket)
            {
                using (await ReadSessionAsync(page.Socket)) { }
                Task? send = null;
                var watching = await Change(() => send = SendWatchAsync(page.Socket, true));
                await send!;
                Check(PlayerRow(watching, "Host").GetProperty("devices").GetInt32() == 1,
                    "only a watching page counts on the host row");
                var client = await ConnectSessionAsync(server, token);
                using (client.Socket)
                {
                    var shared = await Change(() => send = SendControlAsync(client.Socket, SessionJoinText.Replace("Alex", "Host")));
                    await send!;
                    _ = await ReadNextWsMessageOfTypeAsync(client.Socket, "stream");
                    Check(PlayerRow(shared, "Host").GetProperty("devices").GetInt32() == 2,
                        "a session and an old page share the host row");
                    await Change(() => client.Socket.Abort());
                    await client.Done.WaitAsync(token);
                }
                var unwatched = await Change(() => page.Socket.Abort());
                await page.Done.WaitAsync(token);
                Check(PlayerRow(unwatched, "Host").GetProperty("devices").GetInt32() == 0,
                    "closing both host watches clears the count");
            }

            var legacy = Guid.NewGuid();
            var session = Guid.NewGuid();
            async Task<JsonElement> Join(Guid device, string name)
            {
                Task<int?>? joined = null;
                var result = await Change(() => joined = manager.EnsureHeadlessAsync(device, name, token, targetNetId: 1002));
                Check(await joined! == HeadlessClientManager.SlotToPort(2), $"bound {name}");
                return PlayerRow(result, name);
            }
            Check((await Join(legacy, "Alex")).GetProperty("devices").GetInt32() == 1, "old page on the row");
            manager.BeginSessionClaim(session);
            var both = await Join(session, "Alex");
            Check(both.GetProperty("devices").GetInt32() == 2 && both.GetProperty("id").GetString() == id && launches == 1,
                "session and old page share the row and the process");
            manager.EndSessionClaim(session);
            await Change(() => manager.RetainForBrowserReconnect(session, _ => { }));
            var freed = await Change(() => manager.RetainForBrowserReconnect(legacy, _ => { }));
            Check(PlayerRow(freed, "Alex").GetProperty("devices").GetInt32() == 0
                && freed.GetProperty("nameEntry").GetBoolean(), "retained process does not count as a device or block a new name");
            var secondOwner = Guid.NewGuid();
            var replacement = await Join(secondOwner, "Bea");
            Check(replacement.GetProperty("id").GetString() != id && replacement.GetProperty("name").GetString() == "Bea",
                "a new owner gets a new id even before the roster catches up");

            var saved = new RosterFacts(RosterRootScenes.LoadGame,
                new RosterLobby("host", host.Id, true, [host, alex], ["p:1003", "p:1002", "p:94000"]), null);
            var savedList = await Push(saved);
            Check(!savedList.GetProperty("nameEntry").GetBoolean() && savedList.GetProperty("players").GetArrayLength() == 3
                && savedList.GetProperty("players").EnumerateArray().All(row => row.GetProperty("joinable").GetBoolean()),
                "saved lobby adds missing seats once");
            var run = new RosterFacts(RosterRootScenes.Run, null, new RosterRun("host", host.Id,
                [new(host.Id, "Host", null, true, true), new("p:1003", "Cal", null, false, false),
                    new(alex.Id, "Bea", null, false, true), new("p:94000", "Remote", null, false, true)]));
            var playing = await Push(run);
            var cal = PlayerRow(playing, "Cal");
            var bea = PlayerRow(playing, "Bea");
            Check(!playing.GetProperty("nameEntry").GetBoolean() && playing.GetProperty("players").GetArrayLength() == 3
                && !cal.GetProperty("joinable").GetBoolean() && cal.GetProperty("reason").GetString()!.Length > 0
                && bea.GetProperty("joinable").GetBoolean()
                && bea.GetProperty("id").GetString() == replacement.GetProperty("id").GetString(),
                "run shows live and offline places with stable ids");
            foreach (var language in SessionLanguage.All)
            {
                var translated = await Read(list + "?lang=" + language.Tag);
                var offline = PlayerRow(translated, "Cal");
                Check(translated.GetProperty("revision").GetUInt32() == playing.GetProperty("revision").GetUInt32()
                    && !offline.GetProperty("joinable").GetBoolean()
                    && offline.GetProperty("id").GetString() == cal.GetProperty("id").GetString()
                    && offline.GetProperty("reason").GetString() == language.Text("player_offline"),
                    $"{language.Tag}: offline player reason in the same revision");
            }
            Check((await SessionResponseAsync(server, icon, false, token)).Status == 404, "removed character expires with list");

            var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var resume = new ManualResetEventSlim();
            facts.RosterRead = () => { reading.TrySetResult(); resume.Wait(token); return roster; };
            var updating = Push(null);
            try
            {
                await reading.Task.WaitAsync(token);
                Check((await Read()).GetRawText() == playing.GetRawText(), "a concurrent GET reads the last whole document");
            }
            finally { resume.Set(); }
            Check((await updating).GetProperty("players").GetArrayLength() == 0, "unreadable roster clears stale places");
            facts.RosterRead = () => roster;
            var returned = await Push(run);
            var returnedId = PlayerRow(returned, "Bea").GetProperty("id").GetString();
            Check(PlayerRow(returned, "Cal").GetProperty("id").GetString() == cal.GetProperty("id").GetString()
                && returnedId == bea.GetProperty("id").GetString(),
                "an unreadable roster retires neither Cal's offline id nor Bea's connected id");
            await Push(new RosterFacts(RosterRootScenes.MainMenu, null, null));
            var resumed = await Push(run);
            Check(PlayerRow(resumed, "Bea").GetProperty("id").GetString() == returnedId,
                "a temporary menu keeps the connected player's id");
            await Push(lobby);
            clock.Advance(ZeroClientGuard.ReleaseGrace);
            manager.RetainForBrowserReconnect(secondOwner, _ => { });
            await manager.EnsureHeadlessAsync(legacy, "Alex", token, targetNetId: 1002);
            manager.RetainForBrowserReconnect(legacy, _ => { });
            await manager.EnsureHeadlessAsync(secondOwner, "Bea", token, targetNetId: 1002);
            var reclaimed = PlayerRow(await Read(), "Bea");
            Check(reclaimed.GetProperty("id").GetString() != returnedId,
                "a change of owner and back between observations retires the previous id");
            await Change(() => manager.Release(secondOwner));
            var savedAlex = PlayerRow(await Push(saved), "Alex");
            var boundAlex = await Join(legacy, "Alex");
            Check(savedAlex.GetProperty("id").GetString() == boundAlex.GetProperty("id").GetString(),
                "binding the saved owner retires a different dormant claim without replacing the listed id");
            await Change(() => manager.Release(legacy));
            foreach (var empty in new[] { new RosterFacts(RosterRootScenes.MainMenu, null, null),
                run with { Run = run.Run! with { NetType = NetTypeNames.Singleplayer } },
                lobby with { Lobby = lobby.Lobby! with { NetType = NetTypeNames.Singleplayer } } })
            {
                var doc = await Push(empty);
                Check(doc.GetProperty("players").GetArrayLength() == 0 && !doc.GetProperty("nameEntry").GetBoolean(),
                    "no player choice on " + empty.RootScene);
            }

            cap = 64;
            var many = Enumerable.Range(1, 64).Select(i =>
                new RosterRunSeat(i == 1 ? host.Id : $"p:{1000 + i}",
                    string.Concat(Enumerable.Repeat(char.ConvertFromUtf32(0x1F600 + i), 64)),
                    "IRONCLAD", i == 1, false)).ToArray();
            var translatedRoster = PlayerNameRosterTests.Run(many);
            var english = await Push(translatedRoster);
            var englishBytes = await SessionArtifactAsync(server, list, false, token);
            const string ironcladIcon = "/client/session/icon/IRONCLAD.png";
            var englishRows = english.GetProperty("players").EnumerateArray().ToArray();
            Check(englishRows.Length == 64 && englishRows.All(row => row.TryGetProperty("icon", out var image)
                && image.GetString() == ironcladIcon), "long translations cannot remove icons from the English list");
            Check(englishRows.Count(row => row.GetProperty("joinable").GetBoolean()) == 1
                && englishRows.All(row => row.GetProperty("devices").GetInt32() == 0),
                "the large roster contains one ready host and 63 offline seats without devices");
            foreach (var tag in new[] { "en", "unknown" })
                Check((await SessionArtifactAsync(server, list + "?lang=" + tag, false, token)).SequenceEqual(englishBytes),
                    $"{tag}: same bytes as the default list with icons");
            Check((await SessionArtifactAsync(server, ironcladIcon, false, token)).SequenceEqual(new byte[] { 1, 2, 3 }),
                "the icon advertised by the English list stays available");
            var translatedLists = new Dictionary<string, byte[]>();
            foreach (var language in SessionLanguage.All)
            {
                var bytes = await SessionArtifactAsync(server, list + "?lang=" + language.Tag, false, token);
                translatedLists.Add(language.Tag, bytes);
                var translated = JsonSerializer.Deserialize<JsonElement>(bytes);
                var translatedRows = translated.GetProperty("players").EnumerateArray().ToArray();
                var keepsIcons = language.Tag is not ("th" or "ru" or "ja" or "ko");
                Check(bytes.Length <= 65536 && translatedRows.Length == 64
                    && translatedRows.All(row => row.TryGetProperty("icon", out _) == keepsIcons),
                    $"{language.Tag}: only oversized documents drop icons");
                Check(translated.GetProperty("revision").GetUInt32() == english.GetProperty("revision").GetUInt32(),
                    $"{language.Tag}: same revision as the default list");
            }
            Check((await Push(translatedRoster)).GetRawText() == english.GetRawText(),
                "publishing the same large roster keeps the English list unchanged");
            foreach (var (tag, bytes) in translatedLists)
                Check((await SessionArtifactAsync(server, list + "?lang=" + tag, false, token)).SequenceEqual(bytes),
                    $"{tag}: same roster keeps identical localized bytes and revision");

            var largest = PlayerNameRosterTests.Run(many.Select(row => row with { CharacterId = new string('a', 128) }).ToArray());
            var maximum = await Push(largest);
            var ids = maximum.GetProperty("players").EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToList();
            Check(ids.Count == 64 && ids.Distinct().Count() == 64 && ids.All(x => Guid.TryParseExact(x, "N", out _))
                && !maximum.GetProperty("nameEntry").GetBoolean() && Encoding.UTF8.GetByteCount(maximum.GetRawText()) <= 65536,
                "64 players stay within the document and id limits");
            Check(maximum.GetProperty("players").EnumerateArray().All(row =>
                Encoding.UTF8.GetByteCount(row.GetProperty("name").GetString()!) == 256 && !row.TryGetProperty("icon", out _)),
                "maximum display names survive JSON escaping when icons would exceed the limit");
            foreach (var language in SessionLanguage.All)
                Check((await SessionArtifactAsync(server, list + "?lang=" + language.Tag, false, token)).Length <= 65536,
                    $"{language.Tag}: maximum player list fits the document limit");
            Check((await SessionResponseAsync(server, SessionPlayers.IconPrefix + new string('a', 128) + ".png", false, token)).Status == 404,
                "an icon omitted from every localized list is not served");
            Console.WriteLine($"64 players with 256-byte names: {Encoding.UTF8.GetByteCount(maximum.GetRawText())} bytes");
            Check((await Push(largest)).GetRawText() == maximum.GetRawText(),
                "omitting optional icons for space does not change the revision again");

            clock.Advance(ZeroClientGuard.ReleaseGrace);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            facts.RosterRead = () => { started.TrySetResult(); release.Wait(token); return largest; };
            var waiting = SessionResponseAsync(server, list, false, token);
            try
            {
                await started.Task.WaitAsync(token);
                clock.Advance(ZeroClientGuard.ReleaseGrace);
                Check((await waiting).Status == 503, "a missing first publication cannot serve a stale list");
            }
            finally { release.Set(); }
            facts.RosterRead = () => lobby;
            Check((await Read()).GetProperty("players").GetArrayLength() == 2,
                "a new reader recovers after the lost publication");
        }
    }
}
