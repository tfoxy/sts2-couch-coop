using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Protocol;

internal static partial class SessionProfile
{
    internal static bool Enabled => Environment.GetEnvironmentVariable("COUCHCOOP_SESSION_B") != "0";

    internal static readonly IReadOnlyDictionary<string, ulong> Seats = Enumerable.Range(2, 32)
        .ToDictionary(slot => "seat-" + slot.ToString(CultureInfo.InvariantCulture), HeadlessClientManager.SlotToNetId);

    internal static readonly IReadOnlyDictionary<string, string> Actions = new Dictionary<string, string>
    {
        ["confirm"] = "faceSouth",
        ["back"] = "faceEast",
    };

    internal static readonly byte[] Bytes = Document("host",
        "Limit the number of game updates per second for every player.",
        "Reduce work on the host by pausing character animations.", []);

    /// <summary>A profile as served: an offer's size and digest describe exactly these bytes.</summary>
    internal sealed record Artifact(byte[] Bytes, string Sha256);

    private static readonly Artifact Today = Measure(Bytes);
    private static readonly Artifact SeatScope = Measure(SeatScopeDocument([]));
    // One for each decision's definitions, built on first use.
    private static readonly ConditionalWeakTable<IReadOnlyList<JsonElement>, Artifact> WithMod = new();

    /// <summary>
    /// The profile for a viewer with or without minor 1. With it, the touch mod's settings follow those of
    /// this mod, so the caller waits for <see cref="SessionTouch.WaitForDecisionAsync"/> first.
    /// </summary>
    internal static Artifact Served(bool minor1)
    {
        if (!minor1) return Today;
        var touch = SessionTouch.Settings;
        return touch.Count == 0 ? SeatScope
            : WithMod.GetValue(touch, static more => Measure(SeatScopeDocument(more)));
    }

    private static Artifact Measure(byte[] bytes) => new(bytes, Digest(bytes));

    // Minor 1 says what a seat's process does with these settings: they change that seat alone. It adds still particles,
    // the seat's sound, and after it the touch mod's settings.
    private static byte[] SeatScopeDocument(IReadOnlyList<JsonElement> more) => Document("seat",
        "Limit the number of game updates per second for this seat.",
        "Reduce work on the host by pausing character animations for this seat.",
        [new { key = "still_particles", type = "bool", label = "Still particles", @default = true,
            scope = "seat", applies = "live", group = "performance", impact = new[] { "fps", "battery" },
            help = "Reduce work on the host by holding CPU particles for this seat." },
            .. SessionSound.Definitions, .. more.Select(setting => (object)setting)]);

    private static byte[] Document(string scope, string rateHelp, string freezeHelp, IEnumerable<object> more)
        => JsonSerializer.SerializeToUtf8Bytes(new
    {
        schema = 1,
        settings = new object[]
        {
            new { key = "refresh_rate", type = "range", label = "Refresh rate", @default = 24, min = 4, max = 60,
                step = 1, scope, applies = "live", group = "performance", impact = new[] { "fps", "delay", "battery" },
                help = rateHelp },
            new { key = "stream_freeze_spines", type = "bool", label = "Freeze character animations", @default = false,
                scope, applies = "live", group = "performance", impact = new[] { "fps", "battery" },
                help = freezeHelp },
        }.Concat(more),
        presets = new[]
        {
            new { id = "balanced", label = "Balanced", values = new { refresh_rate = 24, stream_freeze_spines = false } },
            new { id = "smooth", label = "Smooth", values = new { refresh_rate = 60, stream_freeze_spines = false } },
        },
        actions = new[]
        {
            new { id = "confirm", label = "Confirm", kind = "confirm" },
            new { id = "back", label = "Back", kind = "trigger" },
        },
        seats = Seats.Keys.Select(id => new { id, label = "Seat " + id[5..] }),
        gestures = new { peek = true, drag = true, scroll = true },
    });

    // Use the same game assembly for ordinary and hot-reloaded session servers.
    private static readonly Lazy<byte[]?> Module = new(() =>
    {
        using var stream = typeof(SessionHandCapture).Assembly.GetManifestResourceStream("CouchCoop.Predictor");
        if (stream is null || stream.Length is < 8 or > 524288) return null;
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    });

    internal static byte[]? Predictor => Enabled && Environment.GetEnvironmentVariable("COUCHCOOP_SESSION_A") != "0"
        ? Module.Value : null;

    internal static object[] Layers(bool isSecure, bool minor1)
    {
        object stream = new { layer = "C", features = new[] { new { id = "stream", label = "Live view" } },
            fallback = "Live view required", requires = new[] { "stream" } };
        if (!Enabled) return [stream];
        var profile = Served(minor1);
        object controls = new { layer = "B", schema = 1, bytes = profile.Bytes.Length, sha256 = profile.Sha256,
            features = new[] { new { id = "controls", label = "Seat and game controls" },
                new { id = "movement", label = "Immediate card movement" },
                new { id = "dragContinuity", label = "Keep dragging after pickup" },
                new { id = "streamIdentity", label = "Extra controls on a shared screen" } },
            fallback = "Use live view without local card movement or added controls",
            requires = new[] { "profile", "movement" } };
        if (!isSecure || Predictor is not { } guest) return [stream, controls];
        return [stream, controls, new { layer = "A", abi = 1, bytes = guest.Length, sha256 = Digest(guest),
            features = new[] { new { id = "prediction", label = "Local aiming and hand layout" } },
            fallback = "Keep extra controls and immediate card movement",
            requires = new[] { "profile", "movement", "prediction" } }];
    }
}

internal sealed record SessionSelection(string Kind, string Id, uint Revision);

// Each view owns a single short-lived availability grant. Refresh, revocation, and authorization
// all serialize on the grant itself. Neither the renderer nor the input thread waits on the network.
internal sealed class SessionChoices
{
    private uint _revision;
    private long _issued;
    private string[] _seats = [];
    private bool _active;

    internal object Publish(uint view, string[] seats, long now, uint? relayRevision = null)
    {
        lock (this)
        {
            var revision = relayRevision ?? checked(_revision + 1);
            SessionWire.Require(revision > _revision);
            _revision = revision;
            _issued = now;
            _seats = seats;
            _active = true;
            return new { type = "choices", viewGeneration = view, revision, actions = SessionProfile.Actions.Keys, seats };
        }
    }

    internal void Clear() { lock (this) _active = false; }

    internal bool Allows(SessionSelection selection, long now, bool seatPipe = false)
    {
        lock (this)
        {
            if (!_active || now < _issued || now - _issued >= 500 || selection.Revision != _revision) return false;
            return selection.Kind switch
            {
                "action" => SessionProfile.Actions.ContainsKey(selection.Id),
                // Only the allocating host has a roster. The authenticated seat checks grant lifetime
                // and identity, while the host checks the actual candidate before and after the round trip.
                "seat" => SessionProfile.Seats.ContainsKey(selection.Id) && (seatPipe || _seats.Contains(selection.Id)),
                _ => false,
            };
        }
    }
}
