using System.Net.WebSockets;
using System.Text.Json;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    private static string IdentityJoinText => ProfileJoinText[..^1] + ",\"minor\":1,\"streamIdentity\":true}";
    private static TaskCompletionSource NewPictureGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal static void DuplicatePictureBindingStaysRejected()
    {
        const string arm = "arm";
        string stream = new('a', 32);
        using var main = new HopCountingMainThread();
        var prior = GameMainThread.Source;
        GameMainThread.Source = main;
        SessionHandCapture.Arm(arm, fixedTime: 0);
        try
        {
            using var first = new CouchCoopWebSocketConnection.ProfilePictures(arm, true, false, () => false, true);
            using var duplicate = new CouchCoopWebSocketConnection.ProfilePictures(arm, true, false, () => false, true);
            using var access = new TestHostBrowserAccess();
            var initial = access.State;
            first.Refresh(initial);
            duplicate.Refresh(initial);
            SessionHandCapture.Connected(11);
            first.Bind(stream);
            duplicate.Bind(stream);
            void Select(uint frame)
            {
                SessionHandCapture.SamplePicture(new(frame, []));
                SessionHandCapture.Selected(11, stream, frame, frame);
            }
            Select(1);
            Expect(first.Read().Picture?.Frame == 1 && duplicate.Read().Picture is null,
                "the first control link owns the stream before access is revoked");
            access.Set(false);
            var revoked = access.State;
            first.Refresh(revoked);
            duplicate.Refresh(revoked);
            first.Refresh(initial); // A late publisher pass must not resume the revoked viewer.
            Expect(first.Read().Picture is null && duplicate.Read().Picture is null,
                "revocation clears all picture grants");
            var samples = 0;
            SessionHandCapture.Sample(2, (_, _) => { samples++; return []; });
            Expect(samples == 0, "revoked links do not sample while their bindings are reserved");
            access.Set(true);
            duplicate.Refresh(access.State);
            first.Refresh(access.State);
            Expect(first.Read().Picture is null && duplicate.Read().Picture is null,
                "renewal does not reuse history from the old access grant");
            Select(2);
            Expect(first.Read().Picture?.Frame == 2 && duplicate.Read().Picture is null,
                "renewing the rejected viewer first cannot transfer an unchanged stream binding");
            first.Refresh(revoked);
            first.Refresh(initial);
            Expect(first.Read().Picture?.Frame == 2, "late access snapshots cannot clear a newer picture grant");
            access.Set(false);
            first.Refresh(access.State);
            duplicate.Bind(new string('b', 32));
            duplicate.Bind(stream);
            Select(3);
            Expect(duplicate.Read().Picture is null,
                "a new competing receipt cannot claim the first link's stream during access loss");
            access.Set(true);
            first.Refresh(access.State);
            Select(4);
            Expect(first.Read().Picture?.Frame == 4 && duplicate.Read().Picture is null,
                "the first binding survives a competing receipt while its publisher is paused");
            first.Dispose();
            duplicate.Bind(new string('c', 32));
            duplicate.Bind(stream);
            Select(5);
            Expect(duplicate.Read().Picture?.Frame == 5, "closing the owning control link releases the stream");
        }
        finally
        {
            SessionHandCapture.Arm(null);
            GameMainThread.Source = prior;
        }
    }

    internal static void UnnamedFixturePictureDoesNotFollowNextViewer()
    {
        var host = new SessionHost { CapturePictures = true };
        var arm = host.SessionPublication.SessionId!;
        string a = new('a', 32), b = new('b', 32), c = new('c', 32);
        SessionHandCapture.Arm(arm, fixedTime: 0);
        try
        {
            host.ClaimPresentationPage("first", "a");
            using (var first = SessionHandCapture.Subscribe(arm, () => { }, new(), out var readFirst, streamIdentity: true))
            {
                host.SelectPicture(7, "707");
                host.PictureReceived(a);
                Expect(first.Bind(a, 499) && readFirst()?.Frame == 7,
                    "the unnamed picture sampled at fixture time zero still binds at 499 ms");
            }
            host.ReleasePresentationPage("first", "a");
            host.ClaimPresentationPage("second", "b");
            using var second = SessionHandCapture.Subscribe(arm, () => { }, new(), out var readSecond, streamIdentity: true);
            host.PictureReceived(b);
            Expect(second.Bind(b) && readSecond() is null,
                "the next viewer cannot receive the unnamed picture from a released page");
            host.SelectPicture(8, "808");
            Expect(readSecond()?.Frame == 8, "the new viewer receives its own picture");
            host.LeavePicture(b);
            host.PictureReceived(c);
            Expect(second.Bind(c) && readSecond() is null,
                "a new stream receipt cannot replay the departed connection's picture");
            host.SelectPicture(9, "909");
            Expect(readSecond()?.Frame == 9, "a returning stream receives its own picture");
            var replacement = new string('e', 32);
            host.PictureReceived(replacement);
            Expect(second.Bind(replacement) && readSecond() is null,
                "a replacement receipt cannot sample an unnamed picture a second time");
            host.ReleasePresentationPage("second", "b");
            host.ClaimPresentationPage("pending", "p");
            host.SelectPicture(10, "1010");
            host.ReleasePresentationPage("pending", "p");
            host.ClaimPresentationPage("last", "l");
            using var last = SessionHandCapture.Subscribe(arm, () => { }, new(), out var readLast, streamIdentity: true);
            var lastStream = new string('d', 32);
            host.PictureReceived(lastStream);
            Expect(last.Bind(lastStream) && readLast() is null, "an unconsumed picture cannot outlive the last page");
            host.ReleasePresentationPage("last", "l");
        }
        finally { SessionHandCapture.Arm(null); }
    }

    // Each choices record starts a publisher pass. By the next one, any pending rows
    // from that pass would have gone out on the same ordered socket.
    private static async Task ExpectNoObjectsAsync(ClientWebSocket socket, CancellationToken token, string reason)
    {
        for (var passes = 0; passes < 2;)
        {
            var record = (await SessionWire.ReadAsync(socket, token, true))!.Value;
            var type = record.GetProperty("type").GetString();
            Expect(type != "objects", reason);
            if (type == "choices") passes++;
        }
    }

    private static async Task RestoredAccessPictureAsync(CancellationToken token, Action<bool, string> check)
    {
        var gate = NewPictureGate();
        var host = new SessionHost { CapturePictures = true, PausedGate = gate };
        SessionHandCapture.Arm(host.SessionPublication.SessionId, fixedTime: 0);
        await WithSessionServerAsync(host, async (server, _, access) =>
        {
            var link = await ConnectSessionAsync(server, token);
            using var socket = link.Socket;
            async Task<JsonElement> Next(string type)
            {
                using var record = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, type));
                return record.RootElement.Clone();
            }
            await SendControlAsync(socket, IdentityJoinText);
            var attemptId = (await Next("attempt")).GetProperty("attemptId").GetString();
            await Next("stream");
            Task Receipt(string streamId) => SendControlAsync(socket, JsonSerializer.Serialize(new
                { type = "firstFrame", viewGeneration = 1, attemptId, streamId }));
            string a = new('a', 32), b = new('b', 32);
            host.SelectPicture(1, "101", a);
            await Receipt(a);
            check((await Next("objects")).GetProperty("frame").GetUInt32() == 1, "the original stream has controls");

            access.Set(false);
            check(!(await Next("access")).GetProperty("allowed").GetBoolean(), "the host revoked access");
            host.LeavePicture(a);
            await host.PicturesPaused.Task.WaitAsync(token);
            access.Set(true);
            check((await Next("access")).GetProperty("allowed").GetBoolean(), "the host restored access");
            // The fixture selects just one picture. Fence its receipt while the publisher
            // is still held at the end of its revoked pass.
            host.SelectPicture(2, "202", b);
            await Receipt(b);
            await SendControlAsync(socket, """{"type":"settings","viewGeneration":1,"values":{"refresh_rate":31}}""");
            while (!(await Next("settings")).GetProperty("values").TryGetProperty("refresh_rate", out var rate)
                || rate.GetInt32() != 31) { }
            check(host.Receipts == 1 && host.PictureReceipts.SequenceEqual([a, b]),
                "the replacement receipt belongs to the original attempt");
            gate.SetResult();
            var objects = await Next("objects");
            check(objects.GetProperty("frame").GetUInt32() == 2
                && objects.GetProperty("objects")[0].GetProperty("instanceId").GetString() == "202",
                "restoring access captures the replacement stream's only picture");
            await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
            await link.Done.WaitAsync(token);
        });
    }

    private static async Task SessionIdentityRoutesAsync(CancellationToken token, Action<bool, string> check)
    {
        DuplicatePictureBindingStaysRejected();
        UnnamedFixturePictureDoesNotFollowNextViewer();
        Console.WriteLine("Session picture ownership regressions: 2 passed.");
        try
        {
            await RestoredAccessPictureAsync(token, check);
            var gate = NewPictureGate();
            var renderer = new SessionHost { CapturePictures = true, SettingsGate = gate };
            SessionHandCapture.Arm(renderer.SessionPublication.SessionId, fixedTime: 0);
            await WithSessionServerAsync(renderer, async (server, _, _) =>
            {
                async Task<(ClientWebSocket Socket, Task Done)> Open(string request)
                {
                    var link = await ConnectSessionAsync(server, token);
                    await SendControlAsync(link.Socket, request);
                    return link;
                }
                var first = await Open(IdentityJoinText);
                using var socket = first.Socket;
                await SharedIdentityPicturesAsync(first, Open, renderer, renderer, gate, token, check);
                foreach (var (join, extra) in new[]
                {
                    (IdentityJoinText, ""),
                    (IdentityJoinText, ",\"streamId\":\"abcd\""),
                    (IdentityJoinText, ",\"streamId\":\"" + new string('A', 32) + "\""),
                    (IdentityJoinText, ",\"streamId\":false"),
                    (ProfileJoinText, ",\"streamId\":\"" + new string('a', 32) + "\""),
                    (SessionJoinText, ",\"streamId\":\"" + new string('a', 32) + "\""),
                })
                {
                    var link = await Open(join);
                    using var rejected = link.Socket;
                    using var attempt = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(rejected, "attempt"));
                    _ = await ReadNextWsMessageOfTypeAsync(rejected, "stream");
                    var id = attempt.RootElement.GetProperty("attemptId").GetString();
                    await SendControlAsync(rejected,
                        JsonSerializer.Serialize(new { type = "firstFrame", viewGeneration = 1, attemptId = id })[..^1] + extra + "}");
                    _ = await ReadNextWsMessageOfTypeAsync(rejected, "denied");
                    await rejected.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
                    await link.Done.WaitAsync(token);
                    check(renderer.Receipts == 3, "malformed or unnegotiated stream identity cannot count an attempt");
                }

                // Existing clients use the original receipt and single-picture fixture command.
                var legacy = await Open(ProfileJoinText);
                using var legacySocket = legacy.Socket;
                using var legacyAttempt = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(legacySocket, "attempt"));
                _ = await ReadNextWsMessageOfTypeAsync(legacySocket, "stream");
                renderer.SelectPicture(5, "505");
                await SendControlAsync(legacySocket, JsonSerializer.Serialize(new { type = "firstFrame", viewGeneration = 1,
                    attemptId = legacyAttempt.RootElement.GetProperty("attemptId").GetString() }));
                using var legacyObjects = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(legacySocket, "objects"));
                check(legacyObjects.RootElement.GetProperty("frame").GetUInt32() == 5
                    && legacyObjects.RootElement.GetProperty("objects").EnumerateArray().ToArray() is [var row]
                    && row.GetProperty("handle").GetString() == "target" && row.GetProperty("instanceId").GetString() == "505"
                    && renderer.Receipts == 4, "a single legacy viewer still receives its original picture rows and receipt");
                await SendControlAsync(legacySocket, """{"type":"leave","viewGeneration":1}""");
                await legacy.Done.WaitAsync(token);

                // C has its descriptor but no capture subscription or picture connection when B joins.
                var plain = await Open(SessionJoinText);
                using var plainSocket = plain.Socket;
                using var plainAttempt = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(plainSocket, "attempt"));
                _ = await ReadNextWsMessageOfTypeAsync(plainSocket, "stream");
                var profile = await Open(ProfileJoinText);
                using var profileSocket = profile.Socket;
                using var profileAttempt = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(profileSocket, "attempt"));
                _ = await ReadNextWsMessageOfTypeAsync(profileSocket, "stream");
                string c = new('c', 32), b = new('b', 32);
                renderer.SelectPicture(17, "701", c);
                await SendControlAsync(plainSocket, JsonSerializer.Serialize(new { type = "firstFrame", viewGeneration = 1,
                    attemptId = plainAttempt.RootElement.GetProperty("attemptId").GetString() }));
                await ExpectNoObjectsAsync(profileSocket, token, "B cannot adopt C's delayed picture connection");
                renderer.SelectPicture(18, "801", b);
                await SendControlAsync(profileSocket, JsonSerializer.Serialize(new { type = "firstFrame", viewGeneration = 1,
                    attemptId = profileAttempt.RootElement.GetProperty("attemptId").GetString() }));
                renderer.LeavePicture(b);
                renderer.SelectPicture(19, "702", c);
                await ExpectNoObjectsAsync(profileSocket, token, "B cannot resume C's picture after its own connection leaves");
                await SendControlAsync(profileSocket, """{"type":"leave","viewGeneration":1}""");
                await profile.Done.WaitAsync(token);
                await SendControlAsync(plainSocket, """{"type":"leave","viewGeneration":1}""");
                await plain.Done.WaitAsync(token);
            });
            SessionHandCapture.Arm("arm", fixedTime: 0);
            await WithSessionServerAsync(new SessionHost(), (_, _, _) =>
                SessionSeatsAsync(token, profile: true, minor1: true, sharedPictures: check));
        }
        finally
        {
            SessionHandCapture.Arm(null);
        }
    }

    // The views really join a server, subscribe to its capture, and send firstFrame on their public sockets.
    // Only the static control's sampled rows and the render worker's selection are synthetic.
    private static async Task SharedIdentityPicturesAsync(
        (ClientWebSocket Socket, Task Done) first, Func<string, Task<(ClientWebSocket Socket, Task Done)>> open,
        SessionHost host, SessionHost renderer, TaskCompletionSource firstGate, CancellationToken token, Action<bool, string> check)
    {
        const string leave = """{"type":"leave","viewGeneration":1}""";
        string a = new('a', 32), b = new('b', 32), c = new('c', 32), d = new('d', 32);
        string Receipt(string attempt, string? streamId) => streamId is null
            ? JsonSerializer.Serialize(new { type = "firstFrame", viewGeneration = 1, attemptId = attempt })
            : JsonSerializer.Serialize(new { type = "firstFrame", viewGeneration = 1, attemptId = attempt, streamId });
        async Task<JsonElement> Next(ClientWebSocket socket, string type)
        {
            using var message = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, type));
            return message.RootElement.Clone();
        }
        async Task<string> Joined(ClientWebSocket socket)
        {
            string? attempt = null;
            bool stream = false;
            while (!stream || attempt is null)
            {
                var message = (await SessionWire.ReadAsync(socket, token, true))!.Value;
                switch (message.GetProperty("type").GetString())
                {
                    case "attempt": attempt = message.GetProperty("attemptId").GetString(); break;
                    case "stream":
                        check(message.GetProperty("descriptor").GetProperty("resourceBase").GetString()
                            == "/render-stream/" + renderer.RenderStreamSeatRoute, "identity join uses its own capture");
                        stream = true;
                        break;
                    case "denied": throw new InvalidOperationException("Identity join denied: " + message.GetRawText());
                }
            }
            return attempt;
        }
        async Task Objects(ClientWebSocket socket, uint frame, string instance, uint? preceding = null)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var message = await Next(socket, "objects");
                var received = message.GetProperty("frame").GetUInt32();
                Expect(message.GetProperty("objects").EnumerateArray().ToArray() is [var row]
                    && row.GetProperty("instanceId").GetString() == instance, $"picture {received} belongs to {instance}");
                if (received == preceding) continue;
                check(received == frame, $"viewer receives only picture {frame} ({instance})");
                return;
            }
        }
        async Task Fence(ClientWebSocket socket, int rate, bool profile = true)
        {
            var key = profile ? "refresh_rate" : "refreshRate";
            await SendControlAsync(socket, JsonSerializer.Serialize(new { type = "settings", viewGeneration = 1,
                values = new Dictionary<string, int> { [key] = rate } }));
            JsonElement settings;
            do { settings = await NextSettingsAsync(socket); }
            while (!settings.GetProperty("values").TryGetProperty(key, out var value) || value.GetInt32() != rate);
        }
        async Task FirstPicture(ClientWebSocket socket, string attempt, TaskCompletionSource gate, uint frame,
            string instance, string streamId)
        {
            await renderer.SettingsWritten.Task.WaitAsync(token);
            renderer.SelectPicture(frame, instance, streamId);
            await SendControlAsync(socket, Receipt(attempt, streamId));
            gate.SetResult();
            // No second sample or selection is made. The first picture arrived before the receipt
            // and before the publisher could even start.
            await Objects(socket, frame, instance);
        }

        var attemptA = await Joined(first.Socket);
        await FirstPicture(first.Socket, attemptA, firstGate, 1, "101", a);

        var gateB = NewPictureGate();
        renderer.SettingsWritten = NewPictureGate();
        renderer.SettingsGate = gateB;
        var secondJoin = SessionProfile.Predictor is null ? IdentityJoinText : IdentityJoinText.Replace("\"B\"", "\"A\"");
        var second = await open(secondJoin[..^1] + ",\"dragContinuity\":true}");
        using var secondSocket = second.Socket;
        var attemptB = await Joined(secondSocket);
        await FirstPicture(secondSocket, attemptB, gateB, 2, "202", b);
        await Fence(first.Socket, 31);
        await Objects(first.Socket, 1, "101");

        // A new receiver on the same attempt updates only that binding, and a replay of its
        // receipt must neither count a second attempt nor change the current grant.
        renderer.LeavePicture(a);
        renderer.SelectPicture(3, "303", c);
        await SendControlAsync(first.Socket, Receipt(attemptA, c));
        await SendControlAsync(first.Socket, Receipt(attemptA, c));
        await Fence(first.Socket, 32);
        await Objects(first.Socket, 3, "303");
        await Fence(secondSocket, 33);
        await Objects(secondSocket, 2, "202");
        check(host.Receipts == 2 && host.PictureReceipts.SequenceEqual([a, b, c]),
            "duplicate and replacement stream receipts count each attempt once");

        renderer.LeavePicture(b);
        await SendControlAsync(secondSocket, leave);
        await second.Done.WaitAsync(token);
        var gateD = NewPictureGate();
        renderer.SettingsWritten = NewPictureGate();
        renderer.SettingsGate = gateD;
        var returned = await open(IdentityJoinText);
        using var returnedSocket = returned.Socket;
        var attemptD = await Joined(returnedSocket);
        await FirstPicture(returnedSocket, attemptD, gateD, 4, "404", d);
        await Fence(first.Socket, 34);
        await Objects(first.Socket, 3, "303");
        check(host.Receipts == 3 && host.PictureReceipts.SequenceEqual([a, b, c, d]),
            "the returning viewer gets a new receipt while the other viewer continues");

        await SendControlAsync(returnedSocket, JsonSerializer.Serialize(new { type = "picture", viewGeneration = 1, streamId = c }));
        _ = await Next(returnedSocket, "denied");
        await returnedSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "received", token);
        await returned.Done.WaitAsync(token);
        check(host.Receipts == 3, "the public socket cannot send a private picture binding");
        renderer.LeavePicture(d);

        // C accepts both forms after a downgrade, since a previously submitted B picture
        // can still be in flight. Neither form counts the attempt again.
        await SendControlAsync(first.Socket, """{"type":"fallback","viewGeneration":1,"layer":"C"}""");
        await SendControlAsync(first.Socket, Receipt(attemptA, new string('e', 32)));
        await SendControlAsync(first.Socket, Receipt(attemptA, null));
        await Fence(first.Socket, 35, profile: false);
        check(host.Receipts == 3, "late receipts after fallback leave the original attempt count intact");

        // The old view fell back to C and its picture connection closed, but its
        // renderer claim still overlaps the return. Exercise both the host and the relay.
        renderer.LeavePicture(c);
        var rejoin = await open(ProfileJoinText);
        using var rejoined = rejoin.Socket;
        _ = await Joined(rejoined);
        renderer.SelectPicture(6, "606", b);
        await ExpectNoObjectsAsync(rejoined, token, "a returning viewer waits for its previous owner entry to end");
        await SendControlAsync(first.Socket, leave);
        await first.Done.WaitAsync(token);
        // The overlap and two publisher passes can outlast picture 6's freshness window.
        // It may already be in flight. A fresh selection on the same connection must arrive.
        renderer.SelectPicture(7, "606", b);
        await Objects(rejoined, 7, "606", preceding: 6);
        await SendControlAsync(rejoined, leave);
        await rejoin.Done.WaitAsync(token);
    }
}
