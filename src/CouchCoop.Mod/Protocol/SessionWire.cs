using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CouchCoop.MirrorProtocol.Envelopes;
using CouchCoop.Mod.Audio.Seat;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Legacy;

namespace CouchCoop.Mod.Protocol;

internal static class SessionWire
{
    internal const string Control = "/client/session/control";
    internal const int Limit = 16384;
    internal const int ObjectLimit = 32768;

    // Only a viewer that asked for minor 1 is answered with the field.
    private static readonly JsonSerializerOptions OfferJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    internal const string HostShaders = "host";

    internal const string AccessOff = "access-off";
    internal const string PictureUnsupported = "picture-unsupported";
    internal const string NameUnknown = "name-unknown";
    internal static string? RefusalText(string? code, SessionLanguage language) => code switch
    {
        AccessOff => language.Text("refusal_access"),
        PictureUnsupported => language.Text("refusal_picture"),
        NameUnknown => language.Text("refusal_name"),
        _ => null,
    };

    internal static byte[] Offer(bool autoSeat, string? anchor, bool isSecure, bool minor1 = false,
        bool webTransport = false, bool audio = false, string? refusal = null, SessionLanguage? language = null,
        SessionSecureWays? secure = null)
    {
        language ??= SessionLanguage.English;
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            sessionVersion = 1, minor = minor1 ? 1 : (int?)null, gameId = "sts2", streamVersions = new[] { 24 }, autoSeat, hostLobby = false,
            refusal = minor1 && !autoSeat && RefusalText(refusal, language) is { } text ? new { code = refusal, text } : null,
            settingsAnchor = anchor switch
            {
                "top-left" or "top-right" or "bottom-left" or "bottom-center" or "bottom-right" => anchor,
                _ => "top-center",
            },
            otherPage = minor1 ? LegacyPage.OtherPage : null,
            players = minor1 ? true : (bool?)null,
            aspect = minor1 ? true : (bool?)null,
            // The seat's game shaders, sent as code for the viewer to run. Offered over HTTP too, as on the game's own page.
            hostShaders = minor1 ? true : (bool?)null,
            webTransport = minor1 && webTransport ? true : (bool?)null,
            audio = minor1 && audio ? true : (bool?)null,
            languages = minor1 ? SessionLanguage.Tags : null,
            secure = minor1 && !isSecure ? secure : null,
            layers = SessionProfile.Layers(isSecure, minor1, language),
        }, OfferJson);
    }

    internal sealed record SessionSecureWays(string? site, string? address, string? way);

    internal static async Task<JsonElement?> ReadAsync(WebSocket socket, CancellationToken token, bool fromProfileSeat = false)
    {
        var limit = fromProfileSeat ? ObjectLimit : Limit;
        var buffer = new byte[limit + 1];
        int length = 0;
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(length), token).ConfigureAwait(false);
            if (part.MessageType == WebSocketMessageType.Close) return null;
            length += part.Count;
            Require(part.MessageType == WebSocketMessageType.Text && length <= limit);
            if (part.EndOfMessage) return Parse(buffer.AsMemory(0, length), fromProfileSeat);
        }
    }

    internal static JsonElement Parse(ReadOnlyMemory<byte> bytes, bool fromProfileSeat = false)
    {
        Require(bytes.Length <= (fromProfileSeat ? ObjectLimit : Limit));
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        var root = doc.RootElement;
        Check(root);
        Require(root.ValueKind == JsonValueKind.Object && Counter(root, "viewGeneration") > 0);
        var type = Id(root.GetProperty("type"));
        Require(bytes.Length <= Limit || type == "objects");
        return root.Clone();
    }

    private static void Check(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in value.EnumerateObject())
                {
                    Require(keys.Add(item.Name) && keys.Count <= 64);
                    Check(item.Value);
                }
                break;
            case JsonValueKind.Array:
                Require(value.GetArrayLength() <= 64);
                foreach (var item in value.EnumerateArray()) Check(item);
                break;
            case JsonValueKind.Number: Require(double.IsFinite(value.GetDouble())); break;
            case JsonValueKind.String: _ = value.GetString(); break;
        }
    }

    internal static void Require(bool condition)
    {
        if (!condition) throw new JsonException("Invalid session record.");
    }

    internal static uint Counter(JsonElement obj, string key)
    {
        var number = obj.GetProperty(key).GetDouble();
        Require(number is >= 0 and <= uint.MaxValue && number == Math.Truncate(number));
        return (uint)number;
    }

    private static string Id(JsonElement value)
    {
        var id = value.GetString()!;
        Require(id is { Length: > 0 and <= 64 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-'));
        return id;
    }

    internal static void Exact(JsonElement obj, params string[] fields)
        => Require(obj.EnumerateObject().Count() == fields.Length && fields.All(f => obj.TryGetProperty(f, out _)));

    internal static string StreamId(JsonElement record)
    {
        var id = record.GetProperty("streamId").GetString();
        Require(id is { Length: 32 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'));
        return id!;
    }

    internal static string Join(JsonElement obj)
    {
        var layer = obj.GetProperty("layer").GetString();
        var profile = (layer == "B" && SessionProfile.Enabled) || (layer == "A" && SessionProfile.Predictor is not null);
        string[] fields = ["type", "viewGeneration", "sessionVersion", "streamVersion", "shaderMode", "layer", "name"];
        if (obj.TryGetProperty("playerId", out var player))
        {
            Require(player.ValueKind == JsonValueKind.String && obj.TryGetProperty("minor", out _)
                && !obj.TryGetProperty("seatId", out _));
            _ = Id(player);
            fields = [.. fields, "playerId"];
        }
        if (profile && obj.TryGetProperty("seatId", out var seat))
        {
            fields = [.. fields, "seatId"];
            Require(SessionProfile.Seats.ContainsKey(Id(seat)));
        }
        if (profile && obj.TryGetProperty("dragContinuity", out var continuity))
        {
            fields = [.. fields, "dragContinuity"];
            Require(continuity.ValueKind == JsonValueKind.True);
        }
        if (profile && obj.TryGetProperty("streamIdentity", out var identity))
        {
            fields = [.. fields, "streamIdentity"];
            Require(identity.ValueKind == JsonValueKind.True);
        }
        if (obj.TryGetProperty("minor", out var minor))
        {
            fields = [.. fields, "minor"];
            // Not GetDouble: a fraction next to 1 would round to it.
            Require(minor.ValueKind == JsonValueKind.Number && minor.TryGetInt32(out var asked) && asked == 1);
        }
        if (obj.TryGetProperty("webTransport", out var transport))
        {
            fields = [.. fields, "webTransport"];
            Require(transport.ValueKind == JsonValueKind.True && obj.TryGetProperty("minor", out _));
        }
        if (obj.TryGetProperty("audio", out var audio))
        {
            fields = [.. fields, "audio"];
            Require(audio.ValueKind == JsonValueKind.True && obj.TryGetProperty("minor", out _));
        }
        if (obj.TryGetProperty("aspect", out var aspect))
        {
            fields = [.. fields, "aspect"];
            Require(obj.TryGetProperty("minor", out _));
            _ = ReadAspect(aspect);
        }
        if (obj.TryGetProperty("lang", out var language))
        {
            fields = [.. fields, "lang"];
            Require(language.ValueKind == JsonValueKind.String && obj.TryGetProperty("minor", out _));
        }
        Exact(obj, fields);
        Require(obj.GetProperty("type").GetString() == "join" && (profile || obj.GetProperty("layer").GetString() == "C")
            && Counter(obj, "sessionVersion") == 1 && Counter(obj, "streamVersion") == 24
            && obj.GetProperty("shaderMode").GetString() is "parametersOnly" or HostShaders);
        var name = obj.GetProperty("name").GetString()!;
        Require(!string.IsNullOrWhiteSpace(name) && Encoding.UTF8.GetByteCount(name) <= 256 && !name.Any(char.IsControl));
        return name;
    }

    internal static double Aspect(JsonElement record, bool minor1)
    {
        Require(minor1);
        Exact(record, "type", "viewGeneration", "aspect");
        Require(record.GetProperty("type").GetString() == "aspect");
        return ReadAspect(record.GetProperty("aspect"));
    }

    private static double ReadAspect(JsonElement value)
    {
        Require(value.ValueKind == JsonValueKind.Number);
        var aspect = value.GetDouble();
        Require(SessionShape.IsValidAspect(aspect));
        return aspect;
    }

    /// <summary>
    /// A settings request. <paramref name="declared"/> are the touch mod's settings the view may change; their
    /// values go to <paramref name="touch"/>. <paramref name="sound"/> takes the game's volumes, which are known to a
    /// view of the profile with the minor alone: without it they are refused.
    /// </summary>
    internal static BrowserSettingsRequestEnvelope Settings(JsonElement obj, bool profile = false,
        IReadOnlyList<string>? declared = null, Dictionary<string, bool>? touch = null,
        Dictionary<GameVolume, int>? sound = null, bool minor1 = false)
    {
        Exact(obj, "type", "viewGeneration", "values");
        var values = obj.GetProperty("values");
        int? rate = null;
        bool? freeze = null;
        bool? particles = null;
        foreach (var item in values.EnumerateObject())
        {
            switch (item.Name)
            {
                case "refreshRate" when !profile:
                case "refresh_rate" when profile:
                    var fps = Counter(values, item.Name);
                    Require(fps is >= 4 and <= 60);
                    rate = (int)fps;
                    break;
                case "streamFreezeSpines" when !profile:
                case "stream_freeze_spines" when profile: freeze = item.Value.GetBoolean(); break;
                case "still_particles" when profile && minor1: particles = item.Value.GetBoolean(); break;
                case var key when sound is not null && SessionSound.Keys.Contains(key):
                    var percent = Counter(values, key);
                    Require(percent <= 100);
                    sound[SessionSound.Volumes.First(setting => setting.Key == key).Volume] = (int)percent;
                    break;
                default:
                    Require(declared?.Contains(item.Name) == true);
                    touch![item.Name] = item.Value.GetBoolean();
                    break;
            }
        }
        // Inside a session request this field is the screen's setting. Only the old page's
        // settings message uses the same envelope field as a per-page vote.
        return new("settings", RefreshRate: rate, StreamFreezeSpines: freeze, StreamStaticParticles: particles);
    }

    /// <summary>The values of a `settings` record to a viewer, or null when none can be reported.</summary>
    internal static object? Values(BrowserSettingsRequestEnvelope settings, bool profile, bool minor1 = false)
    {
        // A view with no cap, or one above the setting's range, has no rate a client accepts.
        int? rate = settings.RefreshRate is >= 4 and <= 60 ? settings.RefreshRate : null;
        if (profile && minor1 && settings.StreamStaticParticles is not null)
            return new { refresh_rate = rate, stream_freeze_spines = settings.StreamFreezeSpines,
                still_particles = settings.StreamStaticParticles };
        if (rate is null && settings.StreamFreezeSpines is null) return null;
        return profile ? new { refresh_rate = rate, stream_freeze_spines = settings.StreamFreezeSpines }
            : new { refreshRate = rate, streamFreezeSpines = settings.StreamFreezeSpines };
    }

    /// <summary>Whether an `audio` request says that the client listens.</summary>
    internal static bool Listening(JsonElement obj)
    {
        Exact(obj, "type", "viewGeneration", "on");
        return obj.GetProperty("on").GetBoolean();
    }

    internal static SessionSelection? Selection(JsonElement obj)
    {
        var action = obj.GetProperty("action");
        var kind = action.GetProperty("kind").GetString();
        if (kind is not ("action" or "seat")) return null;
        Exact(action, "kind", "id", "revision");
        var revision = Counter(action, "revision");
        Require(revision > 0);
        return new(kind, Id(action.GetProperty("id")), revision);
    }

    /// <summary>
    /// An input request. <paramref name="marks"/> is true once the view was told that the host reads pointer
    /// marks; without it a mark is refused like any unknown field.
    /// </summary>
    internal static BrowserInputRequestEnvelope Input(JsonElement obj, uint last, bool echo,
        SessionSelection? selection = null, bool marks = false)
    {
        var tagged = obj.TryGetProperty("inputEcho", out var tag);
        Require(obj.EnumerateObject().Count() == (tagged ? 7 : 6));
        var sequence = Counter(obj, "sequence");
        Require(last != uint.MaxValue && sequence == last + 1 && Counter(obj, "requestId") == sequence);
        var revision = Counter(obj, "displayedRevision");
        var a = obj.GetProperty("action");
        var kind = a.GetProperty("kind").GetString();
        var id = sequence.ToString(CultureInfo.InvariantCulture);
        if (selection is not null)
        {
            Require(!tagged && selection == Selection(obj));
            // Seat selection is an ordered control operation, never a game input.
            return new("input", id, BrowserInputKinds.Pad, Input: SessionProfile.Actions.GetValueOrDefault(selection.Id),
                Ack: true, PresentationRevision: revision);
        }
        if (kind is "action" or "seat") throw new JsonException();
        if (kind is "pad" or "key")
        {
            var key = kind == "pad" ? "input" : "key";
            Exact(a, "kind", key, "pressed");
            var code = Id(a.GetProperty(key));
            return new("input", id, kind, Key: kind == "key" ? code : null, Input: kind == "pad" ? code : null,
                Pressed: a.GetProperty("pressed").GetBoolean(), Ack: true, PresentationRevision: revision);
        }
        var x = a.GetProperty("x").GetDouble();
        var y = a.GetProperty("y").GetDouble();
        string? button = null;
        bool? pressed = null;
        InputEchoTag? inputEcho = null;
        int? device = null;
        var canceled = false;
        if (marks && kind is "move" or "button" && a.TryGetProperty("pointer", out var pointer))
        {
            // The device numbers the game's touch handling tells the two kinds of touch apart by.
            device = pointer.GetString() switch
            {
                "touch" => -1, "touchGesture" => -3, _ => throw new JsonException(),
            };
        }
        string[] Marked(params string[] fields) => device is null ? fields : [.. fields, "pointer"];
        switch (kind)
        {
            case "move": Exact(a, Marked("kind", "x", "y")); break;
            case "wheel":
                Exact(a, "kind", "x", "y", "ticks");
                button = a.GetProperty("ticks").GetDouble() switch
                {
                    1 => "wheel-up", -1 => "wheel-down", _ => throw new JsonException(),
                };
                break;
            case "button":
                var fields = Marked("kind", "x", "y", "button", "pressed");
                pressed = a.GetProperty("pressed").GetBoolean();
                // Only the release of a gesture that was cancelled says so.
                if (device == -3 && pressed == false && a.TryGetProperty("cancelled", out var cancel))
                {
                    Require(cancel.ValueKind == JsonValueKind.True);
                    canceled = true;
                    fields = [.. fields, "cancelled"];
                }
                Exact(a, fields);
                button = a.GetProperty("button").GetString();
                Require(button is "left" or "middle" or "right");
                if (echo && tagged && pressed == false && tag.ValueKind == JsonValueKind.Object
                    && tag.EnumerateObject().Count() == 3)
                {
                    var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(tag.GetRawText()));
                    reader.Read();
                    inputEcho = new InputEchoTagConverter().Read(ref reader, typeof(InputEchoTag), BrowserJson.Options);
                }
                break;
            default: throw new JsonException();
        }
        return new("input", id, kind == "move" ? BrowserInputKinds.Hover : BrowserInputKinds.Click,
            Button: button, CoordX: x, CoordY: y, Pressed: pressed, Ack: true,
            PresentationRevision: revision, InputEcho: inputEcho)
        { PointerDevice = device, PointerCanceled = canceled };
    }
}
