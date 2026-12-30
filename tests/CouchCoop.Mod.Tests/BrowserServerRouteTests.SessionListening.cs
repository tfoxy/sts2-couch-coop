using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using CouchCoop.Mod.Audio.Host;
using CouchCoop.Mod.Audio.Seat;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Tests;
using static TestAssert.InvalidOperation;

// A session client turning its seat's sound on and off: the host's demand on the seat's audio link, and what the
// client is told. The public host, its manager and the link are real; the module and the seats are scripted.
internal sealed partial class BrowserServerRouteTests
{
    private sealed class ListeningModule : IGrcFmodModule
    {
        private readonly ConcurrentQueue<uint> _opened = new();
        private int _closes;
        internal uint[] Opened => [.. _opened];
        internal int Closes => Volatile.Read(ref _closes);
        public void SeatOpen(uint seat) { _opened.Enqueue(seat); GrcStreamAudio.Output(seat, [9, 8, 7]); }
        public void SeatClose(uint seat) => Interlocked.Increment(ref _closes);
        public void LinkIn(uint seat, ReadOnlySpan<byte> message) { }
        public void Observe(uint op, ulong instance, string text, float value = 0) { }
    }

    // The seat's end of one audio link; aborting the socket is the link failing.
    private sealed record ListeningLink(WebSocket? Socket, Task Closed);

    // A seat as its host sees it: the two private pipe routes, with its session records written here.
    private sealed class ScriptedSeat
    {
        private readonly SemaphoreSlim _sending = new(1);
        private WebSocket? _session;
        private int _links;
        internal string Route = "";
        internal bool Track = true;
        // Held: the stream record, and the answer that makes an audio link ready.
        internal Task Stream = Task.CompletedTask, Ready = Task.CompletedTask;
        // Set: audio links are the product's own, one owner of the capture at a time, and the first sees its close
        // only when this is done.
        internal Task? OwnedLinkClose;
        internal readonly Channel<ListeningLink> Links = Channel.CreateUnbounded<ListeningLink>();
        internal int LinkCount => Volatile.Read(ref _links);

        internal async Task SendAsync(object record, CancellationToken token)
        {
            await _sending.WaitAsync(token);
            try
            {
                await _session!.SendAsync(JsonSerializer.SerializeToUtf8Bytes(record).AsMemory(),
                    WebSocketMessageType.Text, true, token);
            }
            finally { _sending.Release(); }
        }

        internal async Task ServeAsync(Stream stream, bool secure, IPAddress remote, CancellationToken token)
        {
            var request = await CouchCoopHttpRequest.TryReadAsync(stream, token) ?? throw new IOException("no request");
            if (request.Path == "/internal/audio-link" && OwnedLinkClose is { } released)
            {
                var first = Interlocked.Increment(ref _links) == 1;
                var serving = GrcAudioLinkConnection.AcceptSeatAsync(
                    new GrcAudioHostTests.LateClose(stream, first ? released : Task.CompletedTask), request, token);
                Links.Writer.TryWrite(new(null, serving));
                await serving;
                return;
            }
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(
                request.Header("Sec-WebSocket-Key")!.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await HttpResponseWriter.WriteRawAsync(stream, 101, "Switching Protocols",
                new Dictionary<string, string> { ["Upgrade"] = "websocket", ["Connection"] = "Upgrade",
                    ["Sec-WebSocket-Accept"] = accept }, cancellationToken: token);
            using var socket = WebSocket.CreateFromStream(stream, true, null, TimeSpan.FromSeconds(30));
            if (request.Path == "/internal/audio-link")
            {
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Interlocked.Increment(ref _links);
                Links.Writer.TryWrite(new(socket, closed.Task));
                try
                {
                    await Ready.WaitAsync(token);
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                    await AudioLinkTransport.RunAsync(socket, AudioLinkTransport.CreateQueue(), _ => { }, stop,
                        acknowledge: true);
                }
                finally { closed.TrySetResult(); }
                return;
            }
            _session = socket;
            try
            {
                if (await SessionWire.ReadAsync(socket, token) is null) return;
                await SendAsync(new { type = "seat", viewGeneration = 1, seatId = Route }, token);
                await SendAsync(new { type = "access", viewGeneration = 1, allowed = true }, token);
                await Stream.WaitAsync(token);
                object descriptor = Track
                    ? new { resourceBase = "/render-stream/" + Route, audio = new { token = SeatAudioToken } }
                    : new { resourceBase = "/render-stream/" + Route };
                await SendAsync(new { type = "stream", viewGeneration = 1, descriptor, presentationRevision = 5 }, token);
                await SendAsync(new { type = "choices", viewGeneration = 1, revision = 1 }, token);
                while (await SessionWire.ReadAsync(socket, token) is { } record
                    && record.GetProperty("type").GetString() != "leave")
                    if (record.GetProperty("type").GetString() == "input")
                        await SendAsync(new { type = "result", viewGeneration = 1,
                            requestId = record.GetProperty("requestId").GetUInt32(), outcome = "ok" }, token);
            }
            // The host closes its end of a relay without a close handshake.
            catch (Exception error) when (error is WebSocketException or IOException or OperationCanceledException) { }
        }
    }

    private sealed class ListeningRig
    {
        public required CouchCoopBrowserServer Server { get; init; }
        public required HeadlessClientManager Manager { get; init; }
        public required Channel<int> Launched { get; init; }
        public required ListeningModule Module { get; init; }
        public readonly List<SeatBrowserPipe> Pipes = [];

        // Joins a viewer, launching the seat it is given. With `until`, returns once that record has arrived.
        public async Task<(ClientWebSocket Socket, Task Done, ScriptedSeat Seat)> JoinAsync(string join,
            CancellationToken token, ScriptedSeat? seat = null, string until = "attempt")
        {
            seat ??= new();
            var viewer = await ConnectSessionAsync(Server, token);
            await SendControlAsync(viewer.Socket, join);
            var slot = await Launched.Reader.ReadAsync(token);
            var port = HeadlessClientManager.SlotToPort(slot);
            seat.Route = Manager.SharedMirrorPathForPort(port)!.Split('=').Last();
            Expect(Manager.TryResolveSeatRelay(seat.Route, out var endpoint, out var credential), "a seat relay");
            Pipes.Add(SeatBrowserPipe.Start(endpoint, credential, seat.ServeAsync));
            var control = HeadlessConnectionControl.Shared.Snapshot().Single(entry => entry.Slot == slot);
            Expect(HeadlessConnectionControl.Shared.Observe(credential, control.Generation,
                new HeadlessConnectionStatus(1, "Connecting", null, null, 1, port,
                    CloudSaveIsolated: true, RelayReady: true)).Accepted, "the seat's heartbeat is accepted");
            _ = await ReadNextWsMessageOfTypeAsync(viewer.Socket, until);
            return (viewer.Socket, viewer.Done, seat);
        }
    }

    private static async Task WithListeningHostAsync(Func<ListeningRig, Task> body)
    {
        var module = new ListeningModule();
        GrcStreamAudio.SetModuleForTest(module);
        try
        {
            var facts = new CouchCoopGameFactsTests.FakeFacts
            {
                RunRead = () => false,
                CapRead = () => 4,
                RosterRead = () => PlayerNameRosterTests.Lobby(
                    new("p:1002", "Alex", null, true), new("p:1003", "Bea", null, true)),
            };
            await CouchCoopGameFactsTests.WithSourceAsync(facts, async () =>
            {
                using var root = new TempStaticRoot();
                var launched = Channel.CreateUnbounded<int>();
                using var manager = new HeadlessClientManager(slot =>
                {
                    launched.Writer.TryWrite(slot);
                    return new HeadlessConnectionLifecycleTests.FakeProcess(41000 + slot);
                }, readinessProbe: null, sharedRelay: true, registerProcessExit: false);
                manager.ConfigureConnectionMonitoring(_ => true, () => 12345);
                using var access = new TestHostBrowserAccess();
                await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                    new CapturingAssetAdapter(), new RecordingSpirectlRuntime().NewEnvelopeFactory(), preferredPort: 0,
                    isHeadlessClient: false, headlessManager: manager, hostBrowserAccess: access,
                    rendererSwapHost: new SessionHost());
                await server.StartAsync();
                var rig = new ListeningRig { Server = server, Manager = manager, Launched = launched, Module = module };
                try { await body(rig); }
                finally
                {
                    foreach (var pipe in rig.Pipes) await pipe.DisposeAsync();
                }
            });
        }
        finally { GrcStreamAudio.SetModuleForTest(null); }
    }

    private static Task ListenAsync(ClientWebSocket socket, bool on)
        => SendControlAsync(socket, $$"""{"type":"audio","viewGeneration":1,"on":{{(on ? "true" : "false")}}}""");

    private static async Task<string> HeardAsync(ClientWebSocket socket)
    {
        using var answer = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "audio"));
        Expect(answer.RootElement.EnumerateObject().Count() == 3
            && answer.RootElement.GetProperty("viewGeneration").GetUInt32() == 1, "an audio answer's members");
        return answer.RootElement.GetProperty("state").GetString()!;
    }

    private static async Task<string> AskAsync(ClientWebSocket socket, bool on)
    {
        await ListenAsync(socket, on);
        return await HeardAsync(socket);
    }

    private static async Task LeaveListeningAsync(ClientWebSocket socket, Task done, CancellationToken token)
    {
        await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
        await done.WaitAsync(token);
    }

    private const string ListeningInput = """
        {"type":"input","viewGeneration":1,"requestId":1,"sequence":1,"displayedRevision":5,
         "action":{"kind":"key","key":"Space","pressed":true}}
        """;

    private static async Task SessionListeningAsync(CancellationToken token, Action<bool, string> check)
    {
        var sharing = SessionRenderer.SharingEnabled;
        try
        {
            SessionRenderer.SharingEnabled = true;
            await WithListeningHostAsync(async rig =>
            {
                var viewer = await rig.JoinAsync(AudioJoinText, token);
                using var first = viewer.Socket;
                var other = await ConnectSessionAsync(rig.Server, token);
                using var second = other.Socket;
                await SendControlAsync(second, AudioJoinText);
                _ = await ReadNextWsMessageOfTypeAsync(second, "attempt");

                check(await AskAsync(first, true) == "on" && await AskAsync(second, true) == "on"
                    && viewer.Seat.LinkCount == 1 && rig.Module.Opened.Length == 1,
                    "two listeners of one seat share its audio link");
                var link = await viewer.Seat.Links.Reader.ReadAsync(token);
                check(await AskAsync(first, false) == "off" && rig.Module.Closes == 0 && !link.Closed.IsCompleted,
                    "muting leaves the other listener's demand");
                check(await AskAsync(first, true) == "on" && viewer.Seat.LinkCount == 1,
                    "unmuting uses the same link");
                await LeaveListeningAsync(first, viewer.Done, token);
                check(rig.Module.Closes == 0 && !link.Closed.IsCompleted && await AskAsync(second, true) == "on"
                    && rig.Module.Opened.Length == 1, "leaving preserves the other listener's sound");
                await LeaveListeningAsync(second, other.Done, token);
                await link.Closed.WaitAsync(token);
                check(rig.Module.Closes == 1, "only the last listener closes the link");
            });
        }
        finally { SessionRenderer.SharingEnabled = sharing; }

        // Refusals: a record that the join did not negotiate, or one ahead of the stream.
        foreach (var negotiated in new[] { false, true })
        {
            await WithListeningHostAsync(async rig =>
            {
                var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var viewer = await rig.JoinAsync(negotiated ? AudioJoinText : SessionJoinText, token,
                    negotiated ? new() { Stream = held.Task } : null, negotiated ? "seat" : "attempt");
                using var socket = viewer.Socket;
                await ListenAsync(socket, true);
                _ = await ReadNextWsMessageOfTypeAsync(socket, "denied");
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
                await viewer.Done.WaitAsync(token);
                check(rig.Module.Opened.Length == 0 && viewer.Seat.LinkCount == 0,
                    negotiated ? "audio ahead of the stream is refused" : "audio without the negotiation is refused");
            });
        }

        await WithListeningHostAsync(async rig =>
        {
            var viewer = await rig.JoinAsync(AudioJoinText, token);
            using var socket = viewer.Socket;
            check(rig.Module.Opened.Length == 0 && viewer.Seat.LinkCount == 0, "nothing is opened before the first on");
            check(await AskAsync(socket, false) == "off" && viewer.Seat.LinkCount == 0, "off before any on");
            check(await AskAsync(socket, true) == "on" && rig.Module.Opened.Length == 1, "on opens the seat's link");
            var link = await viewer.Seat.Links.Reader.ReadAsync(token);
            check(await AskAsync(socket, true) == "on" && viewer.Seat.LinkCount == 1 && rig.Module.Closes == 0,
                "a repeated on is answered and changes nothing");
            check(await AskAsync(socket, false) == "off" && rig.Module.Closes == 1, "off ends the subscription");
            await link.Closed.WaitAsync(token);
            check(await AskAsync(socket, false) == "off" && rig.Module.Closes == 1, "a repeated off too");
            check(await AskAsync(socket, true) == "on" && rig.Module.Opened.Length == 2 && viewer.Seat.LinkCount == 2,
                "on again opens it again");
            await LeaveListeningAsync(socket, viewer.Done, token);
            check(rig.Module.Closes == 2, "leaving ends listening");
        });

        await WithListeningHostAsync(async rig =>
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var viewer = await rig.JoinAsync(AudioJoinText, token, new() { Ready = ready.Task });
            using var socket = viewer.Socket;
            await ListenAsync(socket, true);
            _ = await viewer.Seat.Links.Reader.ReadAsync(token);
            await ListenAsync(socket, false);
            await SendControlAsync(socket, ListeningInput);
            using var next = JsonDocument.Parse((await TryReadWsMessageAsync(socket, 5000))!);
            check(next.RootElement.GetProperty("type").GetString() == "result", "a slow subscribe delays no input result");
            ready.SetResult();
            check(await HeardAsync(socket) == "on" && await HeardAsync(socket) == "off" && rig.Module.Closes == 1,
                "the requests are answered in order");
            await LeaveListeningAsync(socket, viewer.Done, token);
        });

        // An off and an on sent together, while the seat has yet to see the first link's close.
        var prior = GrcAudioCue.SwapForTest(GrcAudioHostTests.Capture());
        try
        {
            await WithListeningHostAsync(async rig =>
            {
                var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var viewer = await rig.JoinAsync(AudioJoinText, token, new() { OwnedLinkClose = released.Task });
                try
                {
                    using var socket = viewer.Socket;
                    check(await AskAsync(socket, true) == "on", "on over the seat's own link");
                    _ = await viewer.Seat.Links.Reader.ReadAsync(token);
                    await ListenAsync(socket, false);
                    await ListenAsync(socket, true);
                    check(await HeardAsync(socket) == "off", "off is answered first");
                    var next = await viewer.Seat.Links.Reader.ReadAsync(token);
                    // Long enough for a seat that refused the link to have done so.
                    await Task.WhenAny(next.Closed, Task.Delay(300, token));
                    released.SetResult();
                    check(await HeardAsync(socket) == "on", "and the on after it, though the seat was still letting go");
                    await LeaveListeningAsync(socket, viewer.Done, token);
                    await next.Closed.WaitAsync(token);
                }
                finally { released.TrySetResult(); }
            });
        }
        finally { GrcAudioCue.SwapForTest(prior); }

        // A socket that drops, and a socket that drops while the link is still opening.
        foreach (var opening in new[] { false, true })
        {
            await WithListeningHostAsync(async rig =>
            {
                var never = new TaskCompletionSource();
                var viewer = await rig.JoinAsync(AudioJoinText, token,
                    opening ? new() { Ready = never.Task } : null);
                using var socket = viewer.Socket;
                await ListenAsync(socket, true);
                var link = await viewer.Seat.Links.Reader.ReadAsync(token);
                if (!opening) Expect(await HeardAsync(socket) == "on", "on");
                socket.Abort();
                await viewer.Done.WaitAsync(token);
                check(rig.Module.Closes == rig.Module.Opened.Length, $"a dropped socket ends listening ({opening})");
                never.SetResult();
                await link.Closed.WaitAsync(token);
            });
        }

        await WithListeningHostAsync(async rig =>
        {
            var join = AudioJoinText.Replace("\"C\"", "\"B\"");
            var viewer = await rig.JoinAsync(join, token, until: "stream");
            using var socket = viewer.Socket;
            // Ahead of the answer, so that the grant is still fresh when the client picks.
            check(await AskAsync(socket, true) == "on", "on with controls");
            var link = await viewer.Seat.Links.Reader.ReadAsync(token);
            await viewer.Seat.SendAsync(new { type = "choices", viewGeneration = 1, revision = 2 }, token);
            uint revision = 0;
            while (revision < 2)
            {
                using var choices = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "choices"));
                revision = choices.RootElement.GetProperty("revision").GetUInt32();
            }
            await SendControlAsync(socket, JsonSerializer.Serialize(new { type = "input", viewGeneration = 1,
                sequence = 1, requestId = 1, displayedRevision = 5,
                action = new { kind = "seat", id = "seat-4", revision } }));
            _ = await ReadNextWsMessageOfTypeAsync(socket, "result");
            await viewer.Done.WaitAsync(token);
            check(rig.Module.Closes == 1, "a seat change ends listening");
            await link.Closed.WaitAsync(token);
        });

        await WithListeningHostAsync(async rig =>
        {
            var alex = await rig.JoinAsync(AudioJoinText, token);
            using var first = alex.Socket;
            var bea = await rig.JoinAsync(AudioJoinText.Replace("Alex", "Bea"), token);
            using var second = bea.Socket;
            check(await AskAsync(first, true) == "on" && await AskAsync(second, true) == "on"
                && rig.Module.Opened.Distinct().Count() == 2, "two clients listen, each to its own seat");
            var link = await bea.Seat.Links.Reader.ReadAsync(token);
            await LeaveListeningAsync(first, alex.Done, token);
            check(rig.Module.Closes == 1 && !link.Closed.IsCompleted && await AskAsync(second, true) == "on"
                && rig.Module.Opened.Length == 2, "one leaving ends its own listening only");
            await LeaveListeningAsync(second, bea.Done, token);
            check(rig.Module.Closes == 2, "no subscription is left");
        });

        await WithListeningHostAsync(async rig =>
        {
            var viewer = await rig.JoinAsync(AudioJoinText, token);
            using var socket = viewer.Socket;
            check(await AskAsync(socket, true) == "on", "on");
            (await viewer.Seat.Links.Reader.ReadAsync(token)).Socket!.Abort();
            check(await HeardAsync(socket) == "unavailable" && rig.Module.Closes == 1,
                "a failing link is told unasked");
            check(await AskAsync(socket, false) == "off", "off after it");
            check(await AskAsync(socket, true) == "on" && viewer.Seat.LinkCount == 2, "a new link can be opened");
            await LeaveListeningAsync(socket, viewer.Done, token);
        });

        // The module switches off while the links stay open: for one seat, then for all.
        await WithListeningHostAsync(async rig =>
        {
            var alex = await rig.JoinAsync(AudioJoinText, token);
            using var first = alex.Socket;
            var bea = await rig.JoinAsync(AudioJoinText.Replace("Alex", "Bea"), token);
            using var second = bea.Socket;
            check(await AskAsync(first, true) == "on" && await AskAsync(second, true) == "on", "both listen");
            GrcStreamAudio.ModuleSaid($"grc_fmod seat {rig.Module.Opened[0]} off: link-protocol");
            check(await HeardAsync(first) == "unavailable" && rig.Module.Closes == 1
                && await AskAsync(second, true) == "on", "a seat switched off is told to its own listener");
            check(await AskAsync(first, true) == "on", "a new link is a new module seat");
            GrcStreamAudio.ModuleSaid("grc_fmod off: bank-load");
            check(await HeardAsync(first) == "unavailable" && await HeardAsync(second) == "unavailable"
                && rig.Module.Closes == 3, "a module switched off is told to every listener");
            check(await AskAsync(first, true) == "unavailable" && rig.Module.Closes == rig.Module.Opened.Length,
                "and stays off");
            await LeaveListeningAsync(first, alex.Done, token);
            await LeaveListeningAsync(second, bea.Done, token);
        });

        await WithListeningHostAsync(async rig =>
        {
            var viewer = await rig.JoinAsync(AudioJoinText, token);
            using var socket = viewer.Socket;
            check(await AskAsync(socket, true) == "on", "on");
            await viewer.Seat.SendAsync(new { type = "access", viewGeneration = 1, allowed = false }, token);
            _ = await ReadNextWsMessageOfTypeAsync(socket, "access");
            check(await AskAsync(socket, true) == "on" && rig.Module.Closes == 0, "revoked access keeps the sound");
            await LeaveListeningAsync(socket, viewer.Done, token);
            check(rig.Module.Closes == 1, "until the client leaves");
        });

        await WithListeningHostAsync(async rig =>
        {
            var viewer = await rig.JoinAsync(AudioJoinText, token, new() { Track = false });
            using var socket = viewer.Socket;
            check(await AskAsync(socket, true) == "unavailable" && viewer.Seat.LinkCount == 0,
                "a view with no track opens no link");
            await LeaveListeningAsync(socket, viewer.Done, token);
        });

        // The packaged file is no library: the seat states its credential and the host cannot load the module.
        await WithListeningHostAsync(async rig =>
        {
            GrcStreamAudio.SetModuleForTest(null);
            var viewer = await rig.JoinAsync(AudioJoinText, token);
            using var socket = viewer.Socket;
            check(await AskAsync(socket, true) == "unavailable", "a module that cannot be loaded is unavailable");
            await (await viewer.Seat.Links.Reader.ReadAsync(token)).Closed.WaitAsync(token);
            check(await AskAsync(socket, true) == "unavailable" && await AskAsync(socket, false) == "off",
                "and the view goes on");
            await LeaveListeningAsync(socket, viewer.Done, token);
        });
    }
}
