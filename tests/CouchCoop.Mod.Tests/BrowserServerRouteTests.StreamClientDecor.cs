using System.Net.WebSockets;
using System.Text.Json;
using CouchCoop.Mod.Server;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    internal static async Task RunStreamStaticParticlesAsync()
    {
        using var root = new TempStaticRoot();
        var renderer = new StaticBackgroundRendererHost();
        var runtime = new RecordingSpirectlRuntime { Mode = RuntimeStateMode.MultiplayerRun };
        await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
            new CapturingAssetAdapter(), runtime.NewEnvelopeFactory(), isHeadlessClient: true,
            rendererSwapHost: renderer, log: _ => { });
        var baseUri = await server.StartAsync();
        async Task Send(ClientWebSocket socket, object message)
        {
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text,
                WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "ping" }), WebSocketMessageType.Text,
                WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
            _ = await ReadNextWsMessageOfTypeAsync(socket, "pong");
        }
        async Task Connect(ClientWebSocket socket)
        {
            await socket.ConnectAsync(new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws",
                Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri, CancellationToken.None);
            _ = await ReadWsMessageAsync(socket);
            await Send(socket, new { type = "renderer", renderer = "stream", rendererProtocol = 2 });
        }
        async Task Desired(bool expected, string message)
            => Expect(await WaitForAsync(() => server.StreamParticleFreezeDesiredForTest == expected), message);

        using var first = new ClientWebSocket();
        await Connect(first);
        await Desired(false, "a page without the field stays faithful");
        await Send(first, new { type = "settings", streamStaticParticles = true });
        await Desired(true, "settings reach the seat aggregate");
        await Send(first, new { type = "settings", staticBg = false });
        await Desired(true, "absent particle demand leaves the vote intact");
        using var second = new ClientWebSocket();
        await Connect(second);
        await Desired(false, "a new non-demanding page restores live particles");
        await Send(second, new { type = "settings", streamStaticParticles = true });
        await Desired(true, "every stream page opted in");
        await Send(second, new { type = "settings", streamStaticParticles = false });
        await Desired(false, "one page retracting restores live particles");
        await CloseWebSocketSilentlyAsync(second);
        await Desired(true, "disconnect removes the non-demanding page");
        renderer.SetArmed(false);
        await Desired(false, "disarming releases the aggregate");
        renderer.SetArmed(true);
        await Desired(true, "arming recomputes retained page demand");
        await Send(first, new { type = "renderer", renderer = "mirror", rendererProtocol = 2 });
        await Desired(false, "leaving the stream removes demand");
        await Send(first, new { type = "renderer", renderer = "stream", rendererProtocol = 2 });
        await Desired(false, "returning to the stream has reset the page vote");
        await Send(first, new { type = "settings", streamStaticParticles = true });
        await Desired(true, "the page can opt in again");
        await server.StopGenerationAsync("test", CancellationToken.None);
        await Desired(false, "server teardown releases demand");
        Console.WriteLine("stream static particles socket lifecycle: 13 checks passed");
    }

    internal static async Task RunStreamClientDecorAsync()
    {
        var checks = 0;
        void Check(bool valid, string message)
        {
            Expect(valid, message);
            checks++;
        }
        using var root = new TempStaticRoot();
        var renderer = new StaticBackgroundRendererHost();
        var runtime = new RecordingSpirectlRuntime { Mode = RuntimeStateMode.MultiplayerRun };
        await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
            new CapturingAssetAdapter(), runtime.NewEnvelopeFactory(), isHeadlessClient: true,
            rendererSwapHost: renderer, log: _ => { });
        var baseUri = await server.StartAsync();
        async Task Send(ClientWebSocket socket, object message)
        {
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text,
                WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "ping" }), WebSocketMessageType.Text,
                WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
            _ = await ReadNextWsMessageOfTypeAsync(socket, "pong");
        }
        async Task Connect(ClientWebSocket socket)
        {
            await socket.ConnectAsync(new UriBuilder(baseUri) { Scheme = "ws", Path = "/ws",
                Query = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0" }.Uri, CancellationToken.None);
            _ = await ReadWsMessageAsync(socket);
            await Send(socket, new { type = "renderer", renderer = "stream", rendererProtocol = 2 });
        }
        async Task Desired(bool decor, bool intents, string message)
            => Check(await WaitForAsync(() => server.StreamDecorFreezeDesiredForTest == decor
                && server.StreamIntentsFreezeDesiredForTest == intents), message);

        using var first = new ClientWebSocket();
        await Connect(first);
        await Desired(true, false, "new pages default decor on and flip-books off");
        await Send(first, new { type = "settings", streamClientFlipbooks = true });
        await Desired(true, false, "an older capture cannot freeze intents even if the page supports flip-books");
        renderer.SetStreamVersion(22);
        await Desired(true, true, "the capable page and the /22 capture can freeze intents");
        await Send(first, new { type = "settings", streamClientDecor = false, streamClientTweens = false });
        await Desired(false, false, "decor opt-out thaws intents even with flip-book capability");
        Check(!server.StreamClientTweensDesiredForTest, "tween opt-out reaches the aggregate");
        await Send(first, new { type = "settings", streamClientDecor = true });
        await Desired(true, true, "settings reach the seat aggregate and keep the page capability");
        await Send(first, new { type = "settings", staticBg = false });
        await Desired(true, true, "unrelated settings leave both votes intact");
        using var second = new ClientWebSocket();
        await Connect(second);
        await Desired(true, false, "a second page vetoes intent freeze until it declares playback capability");
        Check(server.StreamClientTweensDesiredForTest, "any stream page enables tween announcements");
        await Send(first, new { type = "settings", streamClientTweens = true });
        Check(server.StreamClientTweensDesiredForTest, "tween wishes combine independently");
        await Send(second, new { type = "settings", streamClientFlipbooks = true });
        await Desired(true, true, "every stream page wants decor and supports flip-books");
        await Send(second, new { type = "settings", streamClientFlipbooks = false });
        await Desired(true, false, "capability retraction thaws only intents");
        await Send(second, new { type = "settings", streamClientDecor = false });
        await Desired(false, false, "one page retracting restores live decor");
        await CloseWebSocketSilentlyAsync(second);
        await Desired(true, true, "disconnect removes the veto");
        renderer.SetArmed(false);
        await Desired(false, false, "disarming releases both votes");
        renderer.SetArmed(true);
        await Desired(true, true, "arming recomputes retained page demand");
        await Send(first, new { type = "renderer", renderer = "mirror", rendererProtocol = 2 });
        await Desired(false, false, "leaving the stream removes demand");
        await Send(first, new { type = "renderer", renderer = "stream", rendererProtocol = 2 });
        await Desired(true, false, "returning to the stream requires a fresh capability declaration");
        await Send(first, new { type = "settings", streamClientFlipbooks = true });
        await Desired(true, true, "the page can declare its capability again");
        await server.StopGenerationAsync("test", CancellationToken.None);
        await Desired(false, false, "server teardown releases demand");
        Console.WriteLine($"stream client decor/tweens/flip-books socket lifecycle: {checks} checks passed");
    }
}
