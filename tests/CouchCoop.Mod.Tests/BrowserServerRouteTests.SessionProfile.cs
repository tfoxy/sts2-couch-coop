using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    private static readonly string ProfileJoinText = SessionJoinText.Replace("\"C\"", "\"B\"");

    private static async Task ProfileRoutesAsync(CancellationToken token, Action<bool, string> check)
    {
        var prior = Environment.GetEnvironmentVariable("COUCHCOOP_SESSION_B");
        var prediction = Environment.GetEnvironmentVariable("COUCHCOOP_SESSION_A");
        try
        {
            using var resource = typeof(SessionHandCapture).Assembly.GetManifestResourceStream("CouchCoop.Predictor");
#if EXPECT_CLIENT_PREDICTOR
            const bool expectPredictor = true;
#else
            const bool expectPredictor = false;
#endif
            Expect((resource is not null) == expectPredictor, "build profile controls embedded predictor presence");
            using var contents = new MemoryStream();
            resource?.CopyTo(contents);
            var module = contents.ToArray();
            if (resource is not null)
                Expect(module.AsSpan().StartsWith("\0asm\x01\0\0\0"u8), "embedded predictor is a Wasm module");

            Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_A", "1");
            Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_B", "0");
            void Invalid(Action action)
            {
                try { action(); }
                catch (JsonException) { return; }
                throw new InvalidOperationException("Expected a rejected profile record.");
            }
            JsonElement Parse(string raw) => SessionWire.Parse(Encoding.UTF8.GetBytes(raw));
            string[] OfferedLayers()
            {
                using var offer = JsonDocument.Parse(SessionWire.Offer(true, null, isSecure: true));
                return offer.RootElement.GetProperty("layers").EnumerateArray()
                    .Select(layer => layer.GetProperty("layer").GetString()!).ToArray();
            }
            static string Continuity(string join, string value = "true") =>
                join[..^1] + ",\"dragContinuity\":" + value + "}";
            var predictJoin = ProfileJoinText.Replace("\"B\"", "\"A\"");
            Invalid(() => SessionWire.Join(Parse(Continuity(ProfileJoinText))));
            Invalid(() => SessionWire.Join(Parse(ProfileJoinText)));
            Invalid(() => SessionWire.Join(Parse(predictJoin)));
            Expect(OfferedLayers().SequenceEqual(["C"]), "disabling B suppresses B and A even with A forced on");
            Expect(SessionWire.Join(Parse(SessionJoinText)) == "Alex", "C works with profiles disabled");
            Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_B", null);
            Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_A", null);
            await SessionPinsAsync(token, check);
            await SessionMinorArtifactsAsync(token, check);
            SessionMinorJoin(resource is not null, check);
            Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_B", null);
            await SessionHttpAsync(token, check);
            await SessionSeatsAsync(token, profile: true, secure: false);
            string[] expectedLayers = expectPredictor ? ["C", "B", "A"] : ["C", "B"];
            Expect(OfferedLayers().SequenceEqual(expectedLayers), "default offer includes A when the guest is built");
            Expect(SessionWire.Join(Parse(ProfileJoinText)) == "Alex", "default offer supports B");
            Invalid(() => SessionWire.Join(Parse(Continuity(SessionJoinText))));
            Invalid(() => SessionWire.Join(Parse(Continuity(ProfileJoinText, "false"))));
            Invalid(() => SessionWire.Join(Parse(Continuity(ProfileJoinText, "\"true\""))));
            Expect(SessionWire.Join(Parse(Continuity(ProfileJoinText))) == "Alex", "B opts in to drag continuity");
            Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_A", "1");
            Expect(OfferedLayers().SequenceEqual(expectedLayers), "forcing A requires an embedded guest");
            if (resource is null) Invalid(() => SessionWire.Join(Parse(predictJoin)));
            Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_A", null);
            if (resource is not null)
            {
                using var enabled = JsonDocument.Parse(SessionWire.Offer(true, null, isSecure: true));
                var spec = enabled.RootElement.GetProperty("layers")[2];
                Expect(spec.GetProperty("layer").GetString() == "A" && spec.GetProperty("abi").GetInt32() == 1
                    && spec.GetProperty("sha256").GetString() == SessionProfile.Digest(module)
                    && spec.GetProperty("bytes").GetInt32() == module.Length
                    && SessionWire.Join(Parse(Continuity(predictJoin))) == "Alex"
                    && SessionWire.Join(Parse(predictJoin)) == "Alex", "predictor identity and negotiation");
                await WithSessionServerAsync(new SessionHost(), async (server, runtime, access) =>
                {
                    var link = await ConnectSessionAsync(server, token);
                    using var socket = link.Socket;
                    await SendControlAsync(socket, predictJoin);
                    _ = await ReadNextWsMessageOfTypeAsync(socket, "stream");
                    using var running = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "settings"));
                    Expect(running.RootElement.GetProperty("values").GetProperty("refresh_rate").GetInt32() == 60,
                        "an A join reports the running rate");
                    await SendControlAsync(socket, """{"type":"fallback","viewGeneration":1,"layer":"B"}""");
                    await SendControlAsync(socket, """{"type":"settings","viewGeneration":1,"values":{"refresh_rate":24}}""");
                    using var reply = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, "settings"));
                    Expect(reply.RootElement.GetProperty("values").GetProperty("refresh_rate").GetInt32() == 24,
                        "prediction downgrade preserves controls on the same socket");
                    await SendControlAsync(socket, """{"type":"leave","viewGeneration":1}""");
                    await link.Done.WaitAsync(token);
                });
            }
            else Invalid(() => SessionWire.Join(Parse(predictJoin)));
            Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_A", "0");
            Expect(OfferedLayers().SequenceEqual(["C", "B"]), "disabling A preserves B");
            Invalid(() => SessionWire.Join(Parse(predictJoin)));
            using var offer = JsonDocument.Parse(SessionWire.Offer(true, null, isSecure: true));
            var layer = offer.RootElement.GetProperty("layers")[1];
            Expect(layer.GetProperty("features").EnumerateArray().Count(f =>
                f.GetProperty("id").GetString() == "dragContinuity") == 1, "B advertises optional continuity");
            using var profile = JsonDocument.Parse(SessionProfile.Bytes);
            Expect(layer.GetProperty("layer").GetString() == "B" && layer.GetProperty("schema").GetInt32() == 1
                && layer.GetProperty("bytes").GetInt32() == SessionProfile.Bytes.Length
                && layer.GetProperty("sha256").GetString() == SessionProfile.Digest(SessionProfile.Bytes)
                && profile.RootElement.GetProperty("seats").GetArrayLength() == 32
                && profile.RootElement.GetProperty("presets").GetArrayLength() == 2
                && profile.RootElement.GetProperty("actions").GetArrayLength() == 2, "B profile metadata and controls");
            string Pick(string join, string id) => join[..^1] + ",\"seatId\":\"" + id + "\"}";
            Invalid(() => SessionWire.Join(Parse(Pick(SessionJoinText, "seat-2"))));
            Invalid(() => SessionWire.Join(Parse(Pick(ProfileJoinText, "seat-1"))));
            Expect(SessionWire.Join(Parse(Pick(ProfileJoinText, "seat-2"))) == "Alex", "seat selection preserves name");
            Expect(SessionWire.Join(Parse(Continuity(Pick(ProfileJoinText, "seat-2")))) == "Alex",
                "continuity permits an explicit eligible seat");
            var choices = new SessionChoices();
            var seat = new SessionSelection("seat", "seat-3", 1);
            choices.Publish(9, ["seat-3"], 0);
            Expect(choices.Allows(seat, 499) && !choices.Allows(seat, 500)
                && !choices.Allows(seat with { Id = "seat-2" }, 0)
                && !choices.Allows(seat with { Kind = "action" }, 0), "exact active seat and expiry");
            choices.Publish(9, ["seat-3"], 100);
            Expect(!choices.Allows(seat, 101), "refresh supersedes a queued choice");
            choices.Clear();
            Expect(!choices.Allows(seat with { Revision = 2 }, 101), "access loss retires choices");

            var objects = """{"type":"objects","viewGeneration":1,"objects":[]}""";
            var extent = Encoding.UTF8.GetBytes(objects.PadRight(SessionWire.ObjectLimit));
            Invalid(() => SessionWire.Parse(extent));
            _ = SessionWire.Parse(extent, true);
            Invalid(() => SessionWire.Parse(new byte[SessionWire.ObjectLimit + 1], true));
            Invalid(() => SessionWire.Parse(Encoding.UTF8.GetBytes(ProfileJoinText.PadRight(SessionWire.Limit + 1)), true));
            ProfilePictures();
            ProfileDragContinuity();
            ProfilePresentation();

            var host = new SessionHost();
            await WithSessionServerAsync(host, async (server, runtime, access) =>
            {
                var link = await ConnectSessionAsync(server, token);
                using var socket = link.Socket;
                await SendControlAsync(socket, ProfileJoinText);
                _ = await ReadNextWsMessageOfTypeAsync(socket, "stream");
                async Task<JsonElement> Message(string type)
                {
                    using var message = JsonDocument.Parse(await ReadNextWsMessageOfTypeAsync(socket, type));
                    return message.RootElement.Clone();
                }
                Expect((await Message("settings")).GetProperty("values").GetRawText()
                    == """{"refresh_rate":60,"stream_freeze_spines":false}""", "a B join reports the running settings");
                var revision = (await Message("choices")).GetProperty("revision").GetUInt32();
                string Select(int id, uint rev) => JsonSerializer.Serialize(new { type = "input", viewGeneration = 1,
                    requestId = id, sequence = id, displayedRevision = 5, action = new { kind = "action", id = "confirm", revision = rev } });
                await SendControlAsync(socket, Select(1, revision));
                Expect((await Message("result")).GetProperty("outcome").GetString() == "ok"
                    && runtime.LastActionRequest?.ControllerInput == "faceSouth", "confirmed action uses guarded pad path");
                host.Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
                revision = (await Message("choices")).GetProperty("revision").GetUInt32();
                await SendControlAsync(socket, Select(2, revision));
                await host.Queued.Task.WaitAsync(token);
                _ = await Message("choices");
                host.Resume.SetResult();
                Expect((await Message("result")).GetProperty("outcome").GetString() == "refused"
                    && runtime.LastActionRequest?.RequestId == "1", "execution rechecks a refreshed choice");
                await SendControlAsync(socket, """{"type":"settings","viewGeneration":1,"values":{"refresh_rate":24}}""");
                Expect((await Message("settings")).GetProperty("values").GetProperty("refresh_rate").GetInt32() == 24,
                    "profile setting round trip");
                await SendControlAsync(socket, """{"type":"fallback","viewGeneration":1,"layer":"C"}""");
                await SendControlAsync(socket, """{"type":"settings","viewGeneration":1,"values":{"refreshRate":30}}""");
                Expect((await Message("settings")).GetProperty("values").GetProperty("refreshRate").GetInt32() == 30,
                    "C after fallback");
                await SendControlAsync(socket, Select(3, revision));
                _ = await Message("denied");
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "denied", token);
                await link.Done.WaitAsync(token);
            });

            await SessionSeatsAsync(token, profile: true);
            await SessionSeatsAsync(token, profile: true, minor1: true);
        }
        finally
        {
            Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_A", prediction);
            Environment.SetEnvironmentVariable("COUCHCOOP_SESSION_B", prior);
        }
    }

    private static void ProfilePresentation()
    {
        SessionHandCapture.Arm(null);
        SessionHandCapture.PresentationChanged("legacy");
        Expect(!SessionHandCapture.Ready("legacy"), "resize cannot opt an ordinary arm into hand capture");
        try
        {
            SessionHandCapture.Arm("original");
            using var first = SessionHandCapture.Subscribe("original", () => { }, new(), out _);
            SessionHandCapture.PresentationChanged(null);
            SessionHandCapture.PresentationChanged("original");
            Expect(SessionHandCapture.Ready("original"), "unchanged presentation retains its identity");
            SessionHandCapture.PresentationChanged("replacement");
            Expect(!SessionHandCapture.Ready("original") && SessionHandCapture.Ready("replacement"),
                "resize retires the old stream before reconnect");
            using var next = SessionHandCapture.Subscribe("replacement", () => { }, new(), out var read);
            first.Dispose();
            Expect(read() is null, "new stream waits for its own selected picture");
        }
        finally { SessionHandCapture.Arm(null); }
    }

    private static void ProfileDragContinuity()
    {
        var fan = new HandVisual(123, new object(), 21, 0, 0, true, 2, [0, 0, 30, 40], [1, 0, 0, 1, 0, 0],
            Hand: 20, InFan: true);
        var held = fan with { Parent = fan.Hand, InFan = false, Enabled = false, Play = 71, Bits = 4 };
        var table = new HandIdentityTable { DragContinuity = true };
        var first = table.Sample([fan]).Single();
        Expect(first.Drag is { Held: false } && first.Flags == 15 && table.Sample([fan]).Single().Drag == first.Drag,
            "a refresh keeps the fan identity");
        table.Remove(fan.Id);
        table.Added(held.Id, held.Parent);
        var active = table.Sample([held]).Single();
        Expect(active.Drag is { Held: true } && active.Drag.Id == first.Drag!.Id && active.Flags == 1
            && active.Handle == first.Handle && active.Generation == first.Generation + 1
            && table.Sample([held]).Single().Drag == active.Drag, "only the fresh visual generation can continue");

        var marker = first with { Group = null, Flags = 1, Drag = null, Handle = "marker", InstanceId = "124" };
        var picture = new SessionPicture(1, [active, marker]);
        JsonElement Rows(bool enabled) => SessionWire.Parse(new SessionObjectWriter(enabled).Encode(1, picture), true)
            .GetProperty("objects");
        var legacy = Rows(false);
        Expect(!legacy[0].TryGetProperty("drag", out _) && legacy[0].GetProperty("parent").ValueKind == JsonValueKind.Null
            && legacy[1].GetProperty("group").ValueKind == JsonValueKind.Null, "legacy rows omit drag but retain nulls");
        var opted = Rows(true);
        var grant = opted[0].GetProperty("drag");
        Expect(grant.GetProperty("held").GetBoolean() && grant.GetProperty("id").GetString() == first.Drag!.Id
            && !opted[1].TryGetProperty("drag", out _), "drag is present only on authorized rows");
        Expect(new HandIdentityTable().Sample([fan]).Single().Drag is null, "legacy capture never issues a drag ID");

        var other = fan with { Id = 125, Card = new object() };
        var next = table.Sample([held, other])[1];
        table.Remove(other.Id);
        table.Added(other.Id, other.Hand);
        ulong Awaiting(HandVisual holder) => SessionHandCapture.HeldPlay(72, other.Id, holder.Id,
            underHand: true, awaiting: true, enabled: true);
        var queued = held with { Play = Awaiting(held) };
        var otherHeld = other with { Parent = other.Hand, InFan = false, Enabled = false, Play = Awaiting(other), Bits = 4 };
        Expect(queued.Play == 0 && otherHeld.Play == 72, "only the live owner qualifies among awaiting holders");
        var pair = table.Sample([queued, otherHeld]);
        Expect(pair[0].Drag is null && pair[1].Drag is { Held: true } && pair[1].Drag!.Id == next.Drag!.Id
            && next.Drag.Id != first.Drag!.Id, "the queued holder cannot inherit the live play of another holder");
        Expect(table.Sample([otherHeld with { Play = 73 }]).Single().Drag is null,
            "changing the active play retires continuity");
        var returned = table.Sample([fan]).Single();
        Expect(returned.Drag is { Held: false } && returned.Drag.Id != first.Drag!.Id, "return allocates a fresh ID");

        foreach (var reason in new[] { "absent", "disabled", "replaced", "twice", "hand", "play", "wrong parent", "unpaired" })
        {
            table.Sample([fan]);
            if (reason == "absent") table.Sample([]);
            if (reason == "disabled") table.Sample([fan with { Enabled = false }]);
            table.Remove(fan.Id);
            if (reason != "unpaired") table.Added(fan.Id, reason == "wrong parent" ? 22UL : fan.Hand);
            if (reason == "twice")
            {
                table.Remove(fan.Id);
                table.Added(fan.Id, fan.Hand);
            }
            var pickup = reason switch
            {
                "replaced" => held with { Card = new object() },
                "hand" => held with { Hand = 99, Parent = 99 },
                "play" => held with { Play = 0 },
                _ => held,
            };
            Expect(table.Sample([pickup]).Single().Drag is null, $"no drag continuation after {reason}");
        }
    }

    private static void ProfilePictures()
    {
        var identities = new HandIdentityTable();
        var holder = new HandVisual(9007199254740993, new object(), 7, 0, 0, true, 3,
            [0, 0, 30, 40], [0, 1, -1, 0, 80, 20]);
        var initial = identities.Sample([holder]).Single();
        Expect(initial.InstanceId == "9007199254740993" && initial.Generation == 1 && initial.Flags == 15,
            "holder ID remains exact above the double precision boundary");
        var disabled = identities.Sample([holder with { Enabled = false }]).Single();
        var enabled = identities.Sample([holder]).Single();
        Expect(disabled.Generation == 1 && disabled.Flags == 1 && enabled.Generation == 1 && enabled.Flags == 15,
            "disabling a holder removes interaction flags without changing identity");
        holder = holder with { Parent = 8 };
        Expect(identities.Sample([holder]).Single().Generation == 2, "reparent retires the prior generation");
        holder = holder with { Card = new object() };
        Expect(identities.Sample([holder]).Single().Generation == 3, "a pooled card replacement advances the slot");
        identities.Remove(holder.Id);
        Expect(identities.Sample([holder]).Single().Generation == 4, "same-tick remove and reentry");
        Expect(identities.Sample([]).Length == 0 && identities.Sample([holder]).Single().Generation == 5,
            "occlusion clears grants before the next visible hand");
        var markers = new HandIdentityTable();
        var marker = holder with { Bits = 32, Evidence = true, Enabled = false };
        var hidden = markers.Sample([marker]).Single();
        var shown = markers.Sample([marker with { Enabled = true }]).Single();
        Expect(hidden.Flags == 0 && shown.Flags == 1 && shown.Group is null
            && hidden.Generation == shown.Generation && hidden.Handle == shown.Handle,
            "hidden and visible target markers never gain interaction flags");
        var pictures = new SessionFrameHistory();
        pictures.Connected(12);
        var old = new SessionPicture(5, [initial]);
        var current = new SessionPicture(6, identities.Sample([holder]));
        pictures.Sample(old);
        pictures.Sample(current);
        Expect(pictures.Select(12, "a", 1, 5) == old && pictures.Select(12, "a", 2, 6) == current,
            "a held snapshot pairs with its original frame");
        pictures.Sample(new(69, []));
        Expect(pictures.Select(12, "a", 3, 5) is null && pictures.Select(12, "b", 4, 6) is null,
            "expired and unrelated samples never substitute a new pose");
        pictures.Sample(old with { Frame = 7 }, 0);
        pictures.Sample(current with { Frame = 8 }, 0);
        Expect(pictures.Select(12, "a", 4, 7, 499)?.Frame == 7 && pictures.Select(12, "a", 5, 8, 500) is null,
            "a held picture expires before it can establish a fresh grant");
        pictures.Sample(current with { Frame = 9 });
        pictures.Connected(13);
        Expect(pictures.Select(12, "a", 6, 9) is null, "ambiguous streams cannot publish movement");
        var writer = new SessionObjectWriter();
        var bytes = writer.Encode(8, old);
        var value = SessionWire.Parse(bytes, true);
        var row = value.GetProperty("objects")[0];
        Expect(value.GetProperty("frame").GetInt32() == 5 && row.GetProperty("parent").ValueKind == JsonValueKind.Null
            && row.GetProperty("instanceId").GetString() == initial.InstanceId, "full object shape preserves null parent");
        Expect(SessionWire.Parse(writer.Encode(8, old), true).GetProperty("sequence").GetInt32() == 2,
            "refresh increments sequence without inventing a frame");
    }
}
