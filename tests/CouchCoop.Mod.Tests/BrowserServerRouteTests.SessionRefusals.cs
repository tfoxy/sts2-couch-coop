using System.Net.WebSockets;
using System.Text.Json;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Tests;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    private const string EffectsRefusal = "Another device shows this screen with a different setting for game effects. Leave and join again. If it keeps happening, that device has to leave first.";
    private const string PictureRefusal = "The picture could not be started. Try again. If it keeps happening, restart the game on the host.";

    private static async Task<string?> DenialAsync(ClientWebSocket socket)
    {
        using var reply = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "denied"));
        return reply.RootElement.GetProperty("text").GetString();
    }

    // Read through the first input answer so a refusal sent to a running viewer cannot go unnoticed.
    private static async Task<JsonElement> UninterruptedResultAsync(ClientWebSocket socket, string type, CancellationToken token)
    {
        while (true)
        {
            using var message = JsonDocument.Parse(await ReadWsMessageAsync(socket, token));
            var record = message.RootElement;
            var current = record.GetProperty("type").GetString();
            if (current == type) return record.Clone();
            Expect(current != "denied" && (!record.TryGetProperty("rendererState", out var state)
                || state.GetProperty("state").GetString() != "failed"), "the running viewer hears no refusal");
        }
    }

    private static async Task SessionRefusalsAsync(CancellationToken token, Action<bool, string> check)
    {
        async Task Refused(CouchCoopBrowserServer server, string request, string expected, string label)
        {
            var link = await ConnectSessionAsync(server, token);
            using var socket = link.Socket;
            await SendControlAsync(socket, request);
            var text = await DenialAsync(socket);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
            await link.Done.WaitAsync(token);
            check(text == expected, $"{label} refusal: {text}");
        }

        var facts = new CouchCoopGameFactsTests.FakeFacts
        {
            RunRead = () => false,
            CapRead = () => 4,
            RosterRead = () => PlayerNameRosterTests.Lobby(),
        };
        await WithSessionServerAsync(new SessionHost(), async (view, _, access) =>
        {
            access.Set(false);
            await Refused(view, SessionJoinText,
                "The host is not sharing this screen. Turn sharing on in the game on the host, or join as a player.",
                "sharing off");
            await CouchCoopGameFactsTests.WithSourceAsync(facts, SeatRefusalsAsync);
        });

        async Task SeatRefusalsAsync()
        {
            using var root = new TempStaticRoot();
            var launch = false;
            using var manager = new HeadlessClientManager(slot => launch
                ? new HeadlessConnectionLifecycleTests.FakeProcess(41000 + slot) : null,
                (_, _) => Task.FromResult(true), sharedRelay: true, registerProcessExit: false);
            await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: 0,
                isHeadlessClient: false, headlessManager: manager, rendererSwapHost: new SessionHost());
            await server.StartAsync();
            await Refused(server, SessionJoinText,
                "The host could not give you a place in the game. Try again. If it keeps happening, restart the game on the host.",
                "failed launch");

            // Only the join after the availability check registers the name. Take the
            // place on that join's lobby read, before it can bind its choice.
            launch = true;
            var attempts = 0;
            facts.CapRead = () =>
            {
                if (ConnectionRegistry.Shared.Snapshot().Rows.Any(row => row.IsLive && row.DisplayName == "Chris")
                    && Interlocked.Increment(ref attempts) == 1)
                    manager.EnsureHeadlessAsync(Guid.NewGuid(), "Bea", token, targetNetId: 1002).GetAwaiter().GetResult();
                return 4;
            };
            var pick = ProfileJoinText[..^1].Replace("Alex", "Chris") + ",\"seatId\":\"seat-2\"}";
            const string taken = "That place is no longer free. Choose another one.";
            await Refused(server, pick, taken, "taken during assignment");
            Expect(attempts == 1 && !manager.SessionSeatFree(1002) && manager.CanReturnToSessionSeat(1002, "Bea"),
                "the other player took the chosen place between the two reads");
            await Refused(server, pick, taken, "taken before check");
            Expect(attempts == 1, "a place already taken is refused at the first check");
        }
    }
}
