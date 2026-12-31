using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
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

    internal static byte[] Bytes => Served(false).Bytes;

    /// <summary>A profile as served: an offer's size and digest describe exactly these bytes.</summary>
    internal sealed record Artifact(byte[] Bytes, string Sha256);

    private static readonly Lazy<IReadOnlyDictionary<SessionLanguage, Artifact>> HostScope = new(() =>
        BuildProfiles(language => Document(language, "host", [])));
    private static readonly Lazy<IReadOnlyDictionary<SessionLanguage, Artifact>> SeatScope = new(() =>
        BuildProfiles(language => SeatScopeDocument(language, [])));
    // One set of language forms for each decision's definitions, built on first use.
    private static readonly ConditionalWeakTable<IReadOnlyList<JsonElement>, Lazy<IReadOnlyDictionary<SessionLanguage, Artifact>>> WithMod = new();

    /// <summary>
    /// The profile for a viewer with or without minor 1. With it, the touch mod's settings follow those of
    /// this mod, so the caller waits for <see cref="SessionTouch.WaitForDecisionAsync"/> first.
    /// </summary>
    internal static Artifact Served(bool minor1, SessionLanguage? language = null)
    {
        language ??= SessionLanguage.English;
        if (!minor1) return HostScope.Value[language];
        var touch = SessionTouch.Settings;
        return touch.Count == 0 ? SeatScope.Value[language]
            : WithMod.GetValue(touch, static more => new Lazy<IReadOnlyDictionary<SessionLanguage, Artifact>>(
                () => BuildProfiles(locale => SeatScopeDocument(locale, more)))).Value[language];
    }

    private static IReadOnlyDictionary<SessionLanguage, Artifact> BuildProfiles(Func<SessionLanguage, byte[]> document)
        => SessionLanguage.All.ToDictionary(language => language, language =>
        {
            var bytes = document(language);
            return new Artifact(bytes, Digest(bytes));
        });

    // Minor 1 says what a seat's process does with these settings: they change that seat alone. It adds still particles,
    // the seat's sound, and after it the touch mod's settings.
    private static byte[] SeatScopeDocument(SessionLanguage language, IReadOnlyList<JsonElement> more) => Document(language, "seat",
        [new { key = "still_particles", type = "bool", label = language.Text("still_particles_label"), @default = true,
            scope = "seat", applies = "live", group = "performance", impact = new[] { "fps", "battery" },
            help = language.Text("still_particles_help") },
            .. SessionSound.Definitions(language), .. more.Select(setting => LocalizeTouch(setting, language))]);

    private static object LocalizeTouch(JsonElement setting, SessionLanguage language)
    {
        // An installed touch mod may offer additional settings we have no translation for. Keep its
        // definition intact, including optional fields and the exact English bytes.
        if (language == SessionLanguage.English) return setting;
        var key = setting.GetProperty("key").GetString()!;
        var localized = JsonObject.Create(setting)!;
        foreach (var field in new[] { "label", "help" })
            if (localized.ContainsKey(field) && language.TouchText(key, field) is { } text)
                localized[field] = text;
        return localized;
    }

    private static byte[] Document(SessionLanguage language, string scope, IEnumerable<object> more)
        => JsonSerializer.SerializeToUtf8Bytes(new
    {
        schema = 1,
        settings = new object[]
        {
            new { key = "refresh_rate", type = "range", label = language.Text("refresh_rate_label"), @default = 24, min = 4, max = 60,
                step = 1, scope, applies = "live", group = "performance", impact = new[] { "fps", "delay", "battery" },
                help = language.Text("refresh_rate_help_" + scope) },
            new { key = "stream_freeze_spines", type = "bool", label = language.Text("freeze_spines_label"), @default = false,
                scope, applies = "live", group = "performance", impact = new[] { "fps", "battery" },
                help = language.Text("freeze_spines_help_" + scope) },
        }.Concat(more),
        presets = new[]
        {
            new { id = "balanced", label = language.Text("balanced"), values = new { refresh_rate = 24, stream_freeze_spines = false } },
            new { id = "smooth", label = language.Text("smooth"), values = new { refresh_rate = 60, stream_freeze_spines = false } },
        },
        actions = new[]
        {
            new { id = "confirm", label = language.Text("confirm"), kind = "confirm" },
            new { id = "back", label = language.Text("back"), kind = "trigger" },
        },
        seats = Seats.Keys.Select(id => new { id, label = language.Seat(id[5..]) }),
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

    internal static object[] Layers(bool isSecure, bool minor1, SessionLanguage language)
    {
        object stream = new { layer = "C", features = new[] { new { id = "stream", label = language.Text("feature_stream") } },
            fallback = language.Text("fallback_stream"), requires = new[] { "stream" } };
        if (!Enabled) return [stream];
        var profile = Served(minor1, language);
        object controls = new { layer = "B", schema = 1, bytes = profile.Bytes.Length, sha256 = profile.Sha256,
            features = new[] { new { id = "controls", label = language.Text("feature_controls") },
                new { id = "movement", label = language.Text("feature_movement") },
                new { id = "dragContinuity", label = language.Text("feature_drag_continuity") },
                new { id = "streamIdentity", label = language.Text("feature_stream_identity") } },
            fallback = language.Text("fallback_controls"),
            requires = new[] { "profile", "movement" } };
        if (!isSecure || Predictor is not { } guest) return [stream, controls];
        return [stream, controls, new { layer = "A", abi = 1, bytes = guest.Length, sha256 = Digest(guest),
            features = new[] { new { id = "prediction", label = language.Text("feature_prediction") } },
            fallback = language.Text("fallback_prediction"),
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
